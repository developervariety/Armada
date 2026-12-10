namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Microsoft.Extensions.FileSystemGlobbing;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;

    /// <summary>
    /// Local Admiral-owned implementation of code indexing, lexical search, and context-pack generation.
    /// </summary>
    public class CodeIndexService : ICodeIndexService
    {
        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        private string _Header = "[CodeIndexService] ";
        private LoggingModule _Logging;
        private DatabaseDriver _Database;
        private ArmadaSettings _Settings;
        private IGitService _Git;
        private IEmbeddingClient? _EmbeddingClient;
        private IInferenceClient? _InferenceClient;
        private readonly TimeProvider _TimeProvider;
        private PolyglotSymbolExtractor _SymbolExtractor = new PolyglotSymbolExtractor();
        private static readonly ConcurrentDictionary<string, CodeIndexActiveUpdate> _ActiveUpdates = new ConcurrentDictionary<string, CodeIndexActiveUpdate>(StringComparer.OrdinalIgnoreCase);
        // Vector-free projections of recently searched indexes, keyed by vessel. A lexical search
        // scores text alone, and parsing every stored embedding on each call dominates its cost.
        private readonly ConcurrentDictionary<string, LexicalRecordCacheEntry> _LexicalRecordCache = new ConcurrentDictionary<string, LexicalRecordCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly object _LexicalRecordCacheTrimLock = new object();
        private const int _LexicalRecordCacheVesselLimit = 4;
        // A ranked evidence chunk shows at most this many characters; an assigned file shows up to its entry budget.
        private const int _RankedChunkContentLimit = 1200;
        // Lines shown around each cited line range of a sibling file.
        private const int _SiblingWindowPadding = 3;
        private const string _EmbeddingStateDisabled = "Disabled";
        private const string _EmbeddingStateUnavailable = "Unavailable";
        private const string _EmbeddingStateComplete = "Complete";
        private const string _EmbeddingStateIncomplete = "Incomplete";
        private const int _DefaultGraphSearchLimit = 20;
        private const int _DefaultGraphNeighborLimit = 25;
        private const int _DefaultImpactDepth = 3;
        private const int _DefaultImpactResultLimit = 50;
        private const int _DefaultAffectedTestsLimit = 20;
        private const int _DefaultExploreDepth = 2;
        private const int _DefaultExploreResultLimit = 25;
        private const int _DefaultFileStructureLimit = 100;
        private const int _MaxGraphDepth = 8;
        private const int _MaxGraphResults = 200;

        // Search-cost bounds. A dispatch-time context pack passes the ENTIRE mission title+description
        // as the search Goal; a multi-KB structured brief would otherwise blow up SplitQueryTerms into
        // hundreds of distinct terms and drive an O(records x terms x contentLength) lexical scan, so a
        // large brief could hang the caller. These caps make lexical scoring cost independent of brief
        // size: at most _MaxQueryTerms distinct terms are scanned, and the whole-query Contains needle
        // is only run when the query is short enough to be cheap per record.
        internal const int _MaxQueryTerms = 48;
        internal const int _MaxQueryContainsLength = 256;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Armada settings.</param>
        /// <param name="git">Git service.</param>
        /// <param name="embeddingClient">Optional embedding client for semantic indexing and search.</param>
        /// <param name="inferenceClient">Optional inference client (reserved for later layers).</param>
        public CodeIndexService(
            LoggingModule logging,
            DatabaseDriver database,
            ArmadaSettings settings,
            IGitService git,
            IEmbeddingClient? embeddingClient = null,
            IInferenceClient? inferenceClient = null,
            TimeProvider? timeProvider = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Git = git ?? throw new ArgumentNullException(nameof(git));
            _EmbeddingClient = embeddingClient;
            _InferenceClient = inferenceClient;
            _TimeProvider = timeProvider ?? TimeProvider.System;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<CodeIndexStatus> GetStatusAsync(string vesselId, CancellationToken token = default)
        {
            EnsureEnabled();
            if (String.IsNullOrWhiteSpace(vesselId)) throw new ArgumentNullException(nameof(vesselId));

            Vessel vessel = await ReadVesselOrThrowAsync(vesselId, token).ConfigureAwait(false);
            CodeIndexStatus status = await ReadPersistedStatusAsync(vessel).ConfigureAwait(false)
                ?? BuildMissingStatus(vessel);

            status.IndexDirectory = GetVesselIndexDirectory(vessel.Id);
            // A status read is side-effect free: it never clones a missing repository or updates the
            // vessel record. A missing repository is reported by name; an index update repairs it.
            string? repoPath = await TryFindExistingRepositoryPathAsync(vessel, token).ConfigureAwait(false);
            status.RepositoryState = repoPath == null
                ? CodeIndexStatus.RepositoryMissing
                : CodeIndexStatus.RepositoryAvailable;
            status.CurrentCommitSha = await TryResolveCurrentCommitAsync(vessel, token).ConfigureAwait(false);
            status.Freshness = ResolveFreshness(status);
            ApplyActiveUpdateStatus(status);
            return status;
        }

        /// <inheritdoc />
        public async Task<CodeIndexStalenessSummary> GetStalenessSummaryAsync(CancellationToken token = default)
        {
            CodeIndexStalenessSummary summary = new CodeIndexStalenessSummary();
            if (!_Settings.CodeIndex.Enabled)
            {
                return summary;
            }

            List<Vessel> vessels = await _Database.Vessels.EnumerateAsync(token).ConfigureAwait(false);
            foreach (Vessel vessel in vessels)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                CodeIndexStatus? persisted = await ReadPersistedStatusAsync(vessel).ConfigureAwait(false);
                if (persisted == null || String.IsNullOrEmpty(persisted.IndexedCommitSha))
                {
                    continue;
                }

                // Never clone a missing repository from a status scan: a vessel without a usable
                // local repository is reported as not-stale rather than diagnosed.
                if (String.IsNullOrWhiteSpace(vessel.LocalPath) || !Directory.Exists(vessel.LocalPath))
                {
                    continue;
                }

                string? current = await TryResolveCurrentCommitAsync(vessel, token).ConfigureAwait(false);
                if (String.IsNullOrEmpty(current))
                {
                    continue;
                }

                if (!String.Equals(persisted.IndexedCommitSha, current, StringComparison.OrdinalIgnoreCase))
                {
                    summary.StaleVessels.Add(new CodeIndexStaleVessel
                    {
                        VesselId = vessel.Id,
                        VesselName = vessel.Name,
                        IndexedCommitSha = persisted.IndexedCommitSha,
                        CurrentCommitSha = current
                    });
                }
            }

            summary.StaleVesselCount = summary.StaleVessels.Count;
            summary.ScannedUtc = DateTime.UtcNow;
            return summary;
        }

        /// <inheritdoc />
        public Task<bool> IsIndexedAsync(string vesselId, CancellationToken token = default)
        {
            if (!_Settings.CodeIndex.Enabled || String.IsNullOrWhiteSpace(vesselId)) return Task.FromResult(false);
            return Task.FromResult(HasIndexStatus(vesselId.Trim()));
        }

        /// <inheritdoc />
        public async Task<int> SweepStalenessAsync(CancellationToken token = default)
        {
            if (!_Settings.CodeIndex.Enabled)
            {
                return 0;
            }

            int scheduled = 0;
            List<Vessel> vessels = await _Database.Vessels.EnumerateAsync(token).ConfigureAwait(false);
            foreach (Vessel vessel in vessels)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                // Automatic refresh never indexes a vessel for the first time.
                if (!HasIndexStatus(vessel.Id))
                {
                    continue;
                }

                CodeIndexStatus? persisted = await ReadPersistedStatusAsync(vessel).ConfigureAwait(false);
                if (persisted == null || String.IsNullOrEmpty(persisted.IndexedCommitSha))
                {
                    continue;
                }

                if (String.IsNullOrWhiteSpace(vessel.LocalPath) || !Directory.Exists(vessel.LocalPath))
                {
                    continue;
                }

                // Fetch first so a direct origin push is observed: the Armada bare repo does not
                // track the remote by itself, and a staleness check against the last-fetched state
                // would miss exactly the non-landing HEAD changes this sweep exists to catch.
                try
                {
                    await _Git.FetchAsync(vessel.LocalPath, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Debug(_Header + "staleness sweep fetch failed for " + vessel.Id + ": " + ex.Message);
                }

                string? current = await TryResolveCurrentCommitAsync(vessel, token).ConfigureAwait(false);
                if (String.IsNullOrEmpty(current))
                {
                    continue;
                }

                if (String.Equals(persisted.IndexedCommitSha, current, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CodeIndexRefreshScheduler.Schedule(
                    this,
                    _Settings.CodeIndex,
                    _Logging,
                    _Header,
                    vessel.Id,
                    "HEAD change detected outside landing");
                scheduled++;
            }

            if (scheduled > 0)
            {
                _Logging.Info(_Header + "staleness sweep scheduled reindex for " + scheduled + " vessel" + (scheduled == 1 ? "" : "s"));
            }
            return scheduled;
        }

        /// <inheritdoc />
        public async Task<CodeIndexStatus> UpdateAsync(string vesselId, CancellationToken token = default)
        {
            EnsureEnabled();
            if (String.IsNullOrWhiteSpace(vesselId)) throw new ArgumentNullException(nameof(vesselId));

            Vessel vessel = await ReadVesselOrThrowAsync(vesselId, token).ConfigureAwait(false);
            CodeIndexActiveUpdate activeUpdate = new CodeIndexActiveUpdate
            {
                StartedUtc = DateTime.UtcNow,
                HeartbeatUtc = DateTime.UtcNow,
                Stage = "starting"
            };
            if (!_ActiveUpdates.TryAdd(vessel.Id, activeUpdate))
            {
                CodeIndexStatus activeStatus = await GetStatusAsync(vessel.Id, token).ConfigureAwait(false);
                throw new InvalidOperationException(BuildUpdateInProgressMessage(activeStatus));
            }

            try
            {
                SetActiveUpdateProgress(vessel.Id, "resolving repository", null, null);
                string repoPath = await ResolveRepositoryPathAsync(vessel, token).ConfigureAwait(false);

                if (!String.IsNullOrWhiteSpace(vessel.RepoUrl))
                {
                    try
                    {
                        SetActiveUpdateProgress(vessel.Id, "fetching", null, null);
                        await _Git.FetchAsync(repoPath, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "fetch failed for vessel " + vessel.Id + ": " + ex.Message);
                    }
                }

                SetActiveUpdateProgress(vessel.Id, "resolving commit", null, null);
                string commitSha = await ResolveDefaultBranchCommitAsync(repoPath, vessel.DefaultBranch, token).ConfigureAwait(false);
                string vesselIndexDirectory = GetVesselIndexDirectory(vessel.Id);
                Directory.CreateDirectory(vesselIndexDirectory);
                string indexSettingsFingerprint = BuildIndexSettingsFingerprint();
                string embeddingSettingsFingerprint = BuildEmbeddingSettingsFingerprint();
                CodeIndexStatus? previousStatus = await ReadPersistedStatusAsync(vessel).ConfigureAwait(false);

                if (CanReusePersistedIndex(previousStatus, commitSha, indexSettingsFingerprint, embeddingSettingsFingerprint)
                    && !NeedsEmbeddingRetry(previousStatus!))
                {
                    previousStatus!.CurrentCommitSha = commitSha;
                    previousStatus.Freshness = "Fresh";
                    previousStatus.LastError = null;
                    previousStatus.IndexDirectory = vesselIndexDirectory;
                    await WriteStatusAsync(vesselIndexDirectory, previousStatus, token).ConfigureAwait(false);
                    return previousStatus;
                }

                List<CodeIndexRecord> previousRecords = await ReadRecordsAsync(vessel.Id, "Fresh", token).ConfigureAwait(false);
                bool canReuseFileRecords = CanReuseFileRecords(previousStatus, indexSettingsFingerprint, previousRecords);
                bool canReuseEmbeddings = CanReuseEmbeddings(previousStatus, embeddingSettingsFingerprint, previousRecords);
                HashSet<string>? changedPaths = canReuseFileRecords
                    ? await TryGetChangedPathsAsync(repoPath, previousStatus!.IndexedCommitSha!, commitSha, token).ConfigureAwait(false)
                    : null;

                string tempDirectory = Path.Combine(Path.GetTempPath(), "armada-code-index-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDirectory);

                try
                {
                    SetActiveUpdateProgress(vessel.Id, "extracting archive", null, null);
                    await ExtractCommitArchiveAsync(repoPath, commitSha, tempDirectory, token).ConfigureAwait(false);

                    SetActiveUpdateProgress(vessel.Id, "scanning files", null, null);
                    List<CodeIndexRecord> records;
                    if (canReuseFileRecords && changedPaths != null)
                    {
                        DateTime reusedAtUtc = DateTime.UtcNow;
                        // A kept record keeps its vector only when that vector came from the current
                        // embedding provider; otherwise the vector is dropped and embedded again.
                        records = previousRecords
                            .Where(r => !changedPaths.Contains(NormalizeRepoPath(r.Path)))
                            .Select(r => CloneRecordForCommit(r, commitSha, reusedAtUtc, canReuseEmbeddings))
                            .ToList();
                        records.AddRange(BuildRecordsFromDirectory(vessel, commitSha, tempDirectory, changedPaths));
                        records = records
                            .OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(r => r.StartLine)
                            .ToList();
                    }
                    else
                    {
                        records = BuildRecordsFromDirectory(vessel, commitSha, tempDirectory);
                    }

                    int? embeddingDimensions = null;
                    if (_Settings.CodeIndex.UseSemanticSearch && _EmbeddingClient != null)
                    {
                        SetActiveUpdateProgress(vessel.Id, "embedding chunks", 0, records.Count);
                        Dictionary<string, float[]> reusableVectors = BuildReusableVectors(canReuseEmbeddings ? previousRecords : null);
                        previousRecords = null!;
                        embeddingDimensions = await PopulateEmbeddingsAsync(vessel.Id, records, reusableVectors, token).ConfigureAwait(false);
                    }

                    // Release the previous index generation on ALL paths. The semantic block above
                    // already drops it after building reusable vectors, but on the non-semantic path
                    // it would otherwise stay rooted through the signature/write back-half of this
                    // method, doubling the live record set (chunk Content strings) per refresh.
                    previousRecords = null!;

                    List<FileSignatureRecord> signatures = new List<FileSignatureRecord>();
                    if (_Settings.CodeIndex.UseFileSignatures && _InferenceClient != null && _EmbeddingClient != null)
                    {
                        SetActiveUpdateProgress(vessel.Id, "embedding file signatures", 0, records.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).Count());
                        const string signatureSystemPrompt =
                            "You are a codebase analyst. Describe the purpose of the following source file in 1-2 sentences, naming the main types and their responsibilities. Output only the description.";
                        List<IGrouping<string, CodeIndexRecord>> signatureGroups = records.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
                        int signatureProcessed = 0;
                        foreach (IGrouping<string, CodeIndexRecord> group in signatureGroups)
                        {
                            CodeIndexRecord representative = group
                                .OrderBy(r => r.StartLine)
                                .First();

                            string excerpt = representative.Content ?? "";
                            if (excerpt.Length > 2000)
                            {
                                excerpt = excerpt.Substring(0, 2000);
                            }

                            string userMessage = "File: " + representative.Path + "\n\n" + excerpt;
                            try
                            {
                                string signature = (await _InferenceClient.CompleteAsync(signatureSystemPrompt, userMessage, token).ConfigureAwait(false) ?? "").Trim();
                                if (String.IsNullOrWhiteSpace(signature))
                                {
                                    continue;
                                }

                                float[] vector = await _EmbeddingClient.EmbedAsync(signature, token).ConfigureAwait(false);
                                if (vector == null || vector.Length == 0)
                                {
                                    continue;
                                }

                                signatures.Add(new FileSignatureRecord
                                {
                                    VesselId = representative.VesselId,
                                    Path = representative.Path,
                                    CommitSha = representative.CommitSha,
                                    ContentHash = representative.ContentHash,
                                    Language = representative.Language,
                                    Signature = signature,
                                    SignatureVector = vector,
                                    GeneratedAtUtc = DateTime.UtcNow
                                });
                            }
                            catch (Exception ex)
                            {
                                _Logging.Warn(_Header + "signature generation failed for file " + representative.Path + ": " + ex.Message);
                            }
                            finally
                            {
                                signatureProcessed++;
                                LogEmbeddingProgress(signatureProcessed, signatureGroups.Count, vessel.Id, "Embedded file signatures");
                            }
                        }

                        await WriteSignaturesAsync(vessel.Id, signatures, token).ConfigureAwait(false);
                    }

                    CodeIndexStatus status = new CodeIndexStatus
                    {
                        VesselId = vessel.Id,
                        VesselName = vessel.Name,
                        DefaultBranch = vessel.DefaultBranch,
                        IndexedCommitSha = commitSha,
                        CurrentCommitSha = commitSha,
                        IndexedAtUtc = DateTime.UtcNow,
                        Freshness = "Fresh",
                        DocumentCount = CountDocuments(records),
                        ChunkCount = records.Count,
                        IndexDirectory = vesselIndexDirectory,
                        LastError = null,
                        IndexSettingsFingerprint = indexSettingsFingerprint,
                        EmbeddingSettingsFingerprint = embeddingSettingsFingerprint,
                        UseSemanticSearch = _Settings.CodeIndex.UseSemanticSearch,
                        EmbeddingModel = _Settings.CodeIndex.UseSemanticSearch ? ResolveEffectiveEmbeddingModel() : null
                    };
                    ApplyEmbeddingCompleteness(status, records, embeddingDimensions);
                    if (String.Equals(status.EmbeddingState, _EmbeddingStateIncomplete, StringComparison.Ordinal))
                    {
                        _Logging.Warn(_Header + status.MissingEmbeddingCount + " of " + status.ChunkCount + " chunks for vessel " + vessel.Id
                            + " have no embedding; the next index update retries them");
                    }

                    SetActiveUpdateProgress(vessel.Id, "writing index", null, null);
                    await WriteIndexAsync(vesselIndexDirectory, status, records, token).ConfigureAwait(false);
                    SetActiveUpdateProgress(vessel.Id, "writing graph sidecars", null, null);
                    await WriteGraphSidecarsAsync(vesselIndexDirectory, vessel.Id, commitSha, tempDirectory, records, token).ConfigureAwait(false);
                    return status;
                }
                catch (Exception ex)
                {
                    // A failed update keeps the last successful index description (indexed commit,
                    // fingerprints, counts), so the vessel stays enrolled and staleness can still be
                    // measured against the commit its records describe.
                    CodeIndexStatus errorStatus;
                    if (previousStatus != null && !String.IsNullOrWhiteSpace(previousStatus.IndexedCommitSha))
                    {
                        errorStatus = previousStatus;
                    }
                    else
                    {
                        errorStatus = BuildMissingStatus(vessel);
                        errorStatus.IndexedAtUtc = DateTime.UtcNow;
                    }

                    errorStatus.CurrentCommitSha = commitSha;
                    errorStatus.IndexDirectory = vesselIndexDirectory;
                    errorStatus.Freshness = "Error";
                    errorStatus.LastError = ex.Message;
                    await WriteStatusAsync(vesselIndexDirectory, errorStatus, token).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    TryDeleteDirectory(tempDirectory);
                }
            }
            finally
            {
                _ActiveUpdates.TryRemove(vessel.Id, out _);
            }
        }

        /// <inheritdoc />
        public Task<CodeSearchResponse> SearchAsync(CodeSearchRequest request, CancellationToken token = default)
        {
            return SearchCoreAsync(request, lexicalOnly: false, token);
        }

        /// <inheritdoc />
        public Task<CodeSearchResponse> SearchLexicalAsync(CodeSearchRequest request, CancellationToken token = default)
        {
            return SearchCoreAsync(request, lexicalOnly: true, token);
        }

        /// <summary>
        /// Search the vessel index. Search never creates or refreshes an index: a vessel with no index
        /// returns a <see cref="CodeSearchResponse.NotIndexedReason"/> response and nothing reaches the
        /// embedding provider. A lexical-only search scores the existing local index lexically: it
        /// starts no query embedding or graph boost, and it reads a cached text-only projection of the
        /// index that is rebuilt when the index file changes, so its cost stays bounded even when the
        /// caller has no time budget left for the optional stages.
        /// </summary>
        private async Task<CodeSearchResponse> SearchCoreAsync(CodeSearchRequest request, bool lexicalOnly, CancellationToken token)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Query)) throw new ArgumentNullException(nameof(request.Query));

            if (!HasIndexStatus(request.VesselId))
            {
                Vessel notIndexedVessel = await ReadVesselOrThrowAsync(request.VesselId, token).ConfigureAwait(false);
                return new CodeSearchResponse
                {
                    Status = BuildMissingStatus(notIndexedVessel),
                    Query = request.Query,
                    Available = false,
                    UnavailableReason = CodeSearchResponse.NotIndexedReason,
                    Message = BuildNotIndexedMessage(notIndexedVessel)
                };
            }

            CodeIndexStatus status = await GetStatusAsync(request.VesselId, token).ConfigureAwait(false);

            List<CodeIndexRecord> records = lexicalOnly && !request.IncludeEmbeddings
                ? await ReadLexicalRecordsAsync(request.VesselId, token).ConfigureAwait(false)
                : await ReadRecordsAsync(request.VesselId, status.Freshness, token).ConfigureAwait(false);
            string[] terms = SplitQueryTerms(request.Query);
            int limit = ClampLimit(request.Limit, _Settings.CodeIndex.MaxSearchResults);

            float[]? queryVector = null;
            if (!lexicalOnly && _Settings.CodeIndex.UseSemanticSearch && _EmbeddingClient != null)
            {
                try
                {
                    float[] rawQueryVector = await _EmbeddingClient.EmbedAsync(request.Query, token).ConfigureAwait(false);
                    if (rawQueryVector != null && rawQueryVector.Length > 0)
                        queryVector = rawQueryVector;
                }
                catch (Exception ex)
                {
                    // Intentionally swallow ALL embedding failures -- including OperationCanceledException
                    // from a context-pack budget token -- so a slow/timed-out query embedding degrades to
                    // lexical scoring and the top lexical result is still produced. Genuine CALLER
                    // cancellation is re-asserted by BuildContextPackAsync's post-search
                    // token.ThrowIfCancellationRequested() check, so it is never silently lost.
                    _Logging.Warn(_Header + "query embedding failed for vessel " + request.VesselId + ": " + ex.Message);
                }
            }

            Dictionary<string, FileSignatureRecord>? signaturesByPath = null;
            if (_Settings.CodeIndex.UseFileSignatures && queryVector != null)
            {
                List<FileSignatureRecord> signatures = await ReadSignaturesAsync(request.VesselId, token).ConfigureAwait(false);
                signaturesByPath = signatures
                    .Where(s => !String.IsNullOrWhiteSpace(s.Path))
                    .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            }

            Dictionary<string, double> graphBoostsByPath = !lexicalOnly && _Settings.CodeIndex.UseGraphSearchBoosts
                ? await BuildGraphSearchBoostsAsync(request.VesselId, request.Query, token).ConfigureAwait(false)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            List<CodeSearchResult> results = new List<CodeSearchResult>();
            foreach (CodeIndexRecord record in records)
            {
                if (!request.IncludeReferenceOnly && record.IsReferenceOnly) continue;
                if (!String.IsNullOrWhiteSpace(request.PathPrefix) &&
                    !record.Path.StartsWith(NormalizeRepoPath(request.PathPrefix!), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!String.IsNullOrWhiteSpace(request.Language) &&
                    !String.Equals(record.Language, request.Language, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                double score = ScoreRecord(record, request.Query, terms, queryVector);
                if (graphBoostsByPath.TryGetValue(record.Path, out double graphBoost))
                {
                    score += graphBoost;
                }

                if (signaturesByPath != null
                    && queryVector != null
                    && signaturesByPath.TryGetValue(record.Path, out FileSignatureRecord? signatureRecord)
                    && signatureRecord.SignatureVector != null
                    && signatureRecord.SignatureVector.Length > 0)
                {
                    double signatureSimilarity = CosineSimilarity(queryVector, signatureRecord.SignatureVector);
                    score += _Settings.CodeIndex.FileSignatureBoostWeight * signatureSimilarity;
                }

                if (score <= 0) continue;

                results.Add(new CodeSearchResult
                {
                    Score = score,
                    Record = record,
                    Excerpt = BuildExcerpt(record.Content, terms)
                });
            }

            results = results
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.Record.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Record.StartLine)
                .Take(limit)
                .Select(r =>
                {
                    CodeIndexRecord outputRecord = CopyRecord(r.Record, request.IncludeEmbeddings);
                    outputRecord.Freshness = status.Freshness;
                    if (!request.IncludeContent) outputRecord.Content = "";
                    return new CodeSearchResult
                    {
                        Score = r.Score,
                        Record = outputRecord,
                        Excerpt = r.Excerpt
                    };
                })
                .ToList();

            return new CodeSearchResponse
            {
                Status = status,
                Query = request.Query,
                Results = results
            };
        }

        /// <inheritdoc />
        public async Task<CodeIndexStalenessRelevance> GetStalenessRelevanceAsync(string vesselId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(vesselId)) throw new ArgumentNullException(nameof(vesselId));

            CodeIndexStalenessRelevance relevance = new CodeIndexStalenessRelevance { VesselId = vesselId };
            if (!_Settings.CodeIndex.Enabled) return relevance;

            CodeIndexStatus status;
            try
            {
                status = await GetStatusAsync(vesselId, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "staleness relevance: status lookup failed for " + vesselId + ": " + ex.Message);
                relevance.IsRelevant = true;
                relevance.DiffUnavailable = true;
                return relevance;
            }

            relevance.IndexedCommitSha = status.IndexedCommitSha;
            relevance.CurrentCommitSha = status.CurrentCommitSha;
            relevance.IsStale = !String.IsNullOrWhiteSpace(status.IndexedCommitSha)
                && !String.IsNullOrWhiteSpace(status.CurrentCommitSha)
                && !String.Equals(status.IndexedCommitSha, status.CurrentCommitSha, StringComparison.OrdinalIgnoreCase);

            // A fresh (or never-indexed) index has no relevant staleness to weigh.
            if (!relevance.IsStale) return relevance;

            Vessel vessel;
            string repoPath;
            try
            {
                vessel = await ReadVesselOrThrowAsync(vesselId, token).ConfigureAwait(false);
                repoPath = await ResolveRepositoryPathAsync(vessel, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "staleness relevance: repo resolve failed for " + vesselId + ": " + ex.Message);
                relevance.IsRelevant = true;
                relevance.DiffUnavailable = true;
                return relevance;
            }

            HashSet<string>? changed = await TryGetChangedPathsAsync(repoPath, status.IndexedCommitSha!, status.CurrentCommitSha!, token).ConfigureAwait(false);
            if (changed == null)
            {
                // The diff could not be computed: fail safe to relevant so a needed refresh is not skipped.
                relevance.IsRelevant = true;
                relevance.DiffUnavailable = true;
                return relevance;
            }

            relevance.ChangedFileCount = changed.Count;
            foreach (string path in changed)
            {
                if (IsIndexableSourcePath(path)) relevance.ChangedSourceFileCount++;
            }

            relevance.IsRelevant = relevance.ChangedSourceFileCount > 0;
            return relevance;
        }

        /// <inheritdoc />
        public async Task<CodeDuplicateReport> FindDuplicatesAsync(CodeDuplicateRequest request, CancellationToken token = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));

            double threshold = Math.Clamp(request.Threshold ?? _Settings.CodeIndex.DuplicateSimilarityThreshold, 0.5, 1.0);
            int minLines = Math.Clamp(request.MinLines ?? _Settings.CodeIndex.DuplicateMinLines, 1, 200);

            if (!_Settings.CodeIndex.Enabled)
                return UnavailableDuplicateReport(request.VesselId, "disabled", "Code indexing is disabled.", null);

            CodeIndexStatus status = await GetStatusAsync(request.VesselId, token).ConfigureAwait(false);
            if (String.Equals(status.Freshness, "Missing", StringComparison.OrdinalIgnoreCase)
                || String.Equals(status.Freshness, "Error", StringComparison.OrdinalIgnoreCase))
            {
                return UnavailableDuplicateReport(
                    request.VesselId,
                    "index_" + status.Freshness.ToLowerInvariant(),
                    "The code index for this vessel is " + status.Freshness + ", so no comparison ran. Run armada_index_update first.",
                    status);
            }

            List<CodeIndexRecord> records = await ReadRecordsAsync(request.VesselId, status.Freshness, token).ConfigureAwait(false);
            CodeDuplicateReport report = await Task.Run(
                () => CodeDuplicateFinder.Find(records, request, threshold, minLines, token),
                token).ConfigureAwait(false);

            report.Freshness = status.Freshness;
            report.IndexedCommitSha = status.IndexedCommitSha;
            if (!String.Equals(status.Freshness, "Fresh", StringComparison.OrdinalIgnoreCase))
                report.Warnings.Add("The index is " + status.Freshness + " (built at " + (status.IndexedCommitSha ?? "an unknown commit") + "); code changed since then is not compared.");
            if (!report.SimilarityCompared)
                report.Warnings.Add("No embedding vectors were available, so only identical content was compared. Similar code with different names or formatting is not found; enable codeIndex.useSemanticSearch and update the index.");
            if (report.Coverage.WithoutEmbedding > 0 && report.SimilarityCompared)
                report.Warnings.Add(report.Coverage.WithoutEmbedding + " compared chunks had no embedding vector and took part in the identical-content comparison only.");
            if (report.Truncated)
                report.Warnings.Add("Pair collection stopped at its cap, so the groups cover only part of the index. Raise the threshold or narrow the path prefix.");

            return report;
        }

        /// <inheritdoc />
        public async Task<FleetCodeSearchResponse> SearchFleetAsync(FleetCodeSearchRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.FleetId)) throw new ArgumentNullException(nameof(request.FleetId));
            if (String.IsNullOrWhiteSpace(request.Query)) throw new ArgumentNullException(nameof(request.Query));

            List<Vessel> vessels = await _Database.Vessels.EnumerateByFleetAsync(request.FleetId, token).ConfigureAwait(false);
            int vesselCount = vessels.Count;
            int perVesselDefault = ClampLimit(0, _Settings.CodeIndex.MaxSearchResults);
            int requestedLimit = request.Limit > 0 ? request.Limit : perVesselDefault * Math.Max(1, vesselCount);
            int limit = Math.Min(50, requestedLimit);
            if (limit < 1) limit = 1;

            List<FleetCodeSearchResult> merged = new List<FleetCodeSearchResult>();
            List<string> warnings = new List<string>();
            List<string> notIndexed = new List<string>();

            foreach (Vessel vessel in vessels)
            {
                try
                {
                    CodeSearchRequest vesselRequest = new CodeSearchRequest
                    {
                        VesselId = vessel.Id,
                        Query = request.Query,
                        Limit = limit,
                        PathPrefix = request.PathPrefix,
                        Language = request.Language,
                        IncludeContent = request.IncludeContent,
                        IncludeReferenceOnly = request.IncludeReferenceOnly,
                        IncludeEmbeddings = request.IncludeEmbeddings
                    };

                    CodeSearchResponse search = await SearchAsync(vesselRequest, token).ConfigureAwait(false);
                    if (!search.Available)
                    {
                        if (String.Equals(search.UnavailableReason, CodeSearchResponse.NotIndexedReason, StringComparison.Ordinal))
                            notIndexed.Add(vessel.Id);
                        warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + ") " + search.UnavailableReason + ": " + search.Message);
                        continue;
                    }

                    if (!String.Equals(search.Status.Freshness, "Fresh", StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + ") index freshness is " + search.Status.Freshness);
                    }

                    if (!String.IsNullOrWhiteSpace(search.Status.LastError))
                    {
                        warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + ") index error: " + search.Status.LastError);
                    }

                    foreach (CodeSearchResult result in search.Results)
                    {
                        merged.Add(new FleetCodeSearchResult
                        {
                            VesselId = vessel.Id,
                            VesselName = vessel.Name,
                            Score = result.Score,
                            Record = result.Record,
                            Excerpt = result.Excerpt
                        });
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + ") search failed: " + ex.Message);
                }
            }

            List<FleetCodeSearchResult> results = merged
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.Record.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Record.StartLine)
                .Take(limit)
                .ToList();

            return new FleetCodeSearchResponse
            {
                FleetId = request.FleetId,
                Query = request.Query,
                Results = results,
                Warnings = warnings,
                NotIndexedVesselIds = notIndexed
            };
        }

        /// <inheritdoc />
        public async Task<ContextPackResponse> BuildContextPackAsync(ContextPackRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Goal)) throw new ArgumentNullException(nameof(request.Goal));

            if (!HasIndexStatus(request.VesselId))
            {
                Vessel notIndexedVessel = await ReadVesselOrThrowAsync(request.VesselId, token).ConfigureAwait(false);
                return BuildNotIndexedContextPack(notIndexedVessel, request.Goal);
            }

            long totalStarted = _TimeProvider.GetTimestamp();

            int tokenBudget = request.TokenBudget;
            if (tokenBudget < 500) tokenBudget = 500;
            if (tokenBudget > 20000) tokenBudget = 20000;

            int maxResults = request.MaxResults ?? _Settings.CodeIndex.MaxContextPackResults;
            maxResults = ClampLimit(maxResults, _Settings.CodeIndex.MaxContextPackResults);

            // Hard server-side time budget for the WHOLE build, including the initial search/embedding
            // phase. The budget token is linked to the caller token: caller cancellation still surfaces
            // as OperationCanceledException, but a budget overrun degrades gracefully -- we stage the best
            // (search-only / partial) pack assembled so far instead of timing out and staging nothing.
            // A relevant partial pack beats no pack on a large vessel.
            // The budget timer and every elapsed measurement run on the injected time provider, so budget
            // expiry is an event the host clock drives rather than a race against host load.
            int budgetMs = _Settings.CodeIndex.ContextPackBudgetMs;
            using CancellationTokenSource budgetTimer = new CancellationTokenSource(TimeSpan.FromMilliseconds(budgetMs), _TimeProvider);
            using CancellationTokenSource budgetCts = CancellationTokenSource.CreateLinkedTokenSource(token, budgetTimer.Token);
            CancellationToken budgetToken = budgetCts.Token;

            List<string> warnings = new List<string>();

            CodeSearchRequest searchRequest = new CodeSearchRequest
            {
                VesselId = request.VesselId,
                Query = request.Goal,
                Limit = maxResults,
                IncludeContent = true,
                IncludeReferenceOnly = false
            };

            long searchStarted = _TimeProvider.GetTimestamp();
            CodeSearchResponse search;
            try
            {
                search = await SearchCoreAsync(searchRequest, lexicalOnly: request.LexicalOnly, budgetToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && budgetToken.IsCancellationRequested)
            {
                // The budget ran out before search produced results -- on a loaded host that can happen
                // before the local index is even read. The budget bounds the optional slow stages, so
                // rerun the search lexically on the caller token: one local read, no indexing, embedding
                // or graph boost. The search-only warning below records the expiry.
                search = await SearchCoreAsync(searchRequest, lexicalOnly: true, token).ConfigureAwait(false);
            }
            long searchElapsedMs = (long)_TimeProvider.GetElapsedTime(searchStarted).TotalMilliseconds;

            // Caller cancellation always wins over budget degradation: a genuinely cancelled caller token
            // must surface as OperationCanceledException, never a silently degraded pack. The query
            // embedding catch inside SearchAsync swallows OperationCanceledException so a budget-expired
            // embedding can fall back to lexical scoring (the top lexical result is still produced); this
            // post-search check restores caller-cancel propagation while leaving budget-expiry to degrade.
            token.ThrowIfCancellationRequested();

            // If only the budget (not the caller) expired during search, the lexical results scored before
            // expiry are still in hand. Skip the heavy graph/impact expansion and summarizer and stage that
            // search-only pack rather than blowing through the dispatch/client timeout.
            bool budgetExpiredDuringSearch = budgetToken.IsCancellationRequested;
            if (budgetExpiredDuringSearch)
            {
                warnings.Add("context_pack_budget_expired: search exceeded " + budgetMs + "ms budget; returning search-only pack");
                _Logging.Warn(_Header + "context pack budget expired during search for vessel " + request.VesselId + "; returning search-only pack");
            }

            // Large vessels skip graph/impact expansion automatically. The indexed document count is a
            // cheap proxy for repo size; the fast-pack threshold lets operators tune when the search-only
            // path is preferred. A vessel over the threshold still gets the top lexical/semantic search
            // results, preserving relevance while avoiding the heavy symbol-graph traversal (ComputeImpact
            // over many seeds plus per-symbol source reads) that times out on big repositories.
            bool fastPackFallbackUsed = request.FastPackOnly || request.LexicalOnly || budgetExpiredDuringSearch;
            if (!fastPackFallbackUsed && search.Status.DocumentCount > _Settings.CodeIndex.FastPackFileThreshold)
            {
                fastPackFallbackUsed = true;
                warnings.Add("fast_pack_threshold: vessel has " + search.Status.DocumentCount + " indexed document(s) exceeding threshold " + _Settings.CodeIndex.FastPackFileThreshold + "; using search-only pack");
            }

            // When the caller requests a search-only fast pack, the vessel is large, or the budget already
            // expired during search, skip graph/impact expansion entirely. GraphIncludedFiles stays empty
            // and GraphExpansionUsed stays false. Otherwise run the expansion under the budget token so a
            // slow traversal degrades to the search-only pack instead of overrunning the hard ceiling.
            GraphContextPackExpansion graphExpansion = new GraphContextPackExpansion();
            if (!fastPackFallbackUsed)
            {
                try
                {
                    graphExpansion = await BuildGraphContextPackExpansionAsync(request.VesselId, request.Goal, search, budgetToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && budgetToken.IsCancellationRequested)
                {
                    fastPackFallbackUsed = true;
                    warnings.Add("context_pack_budget_expired: graph expansion exceeded " + budgetMs + "ms budget; returning search-only pack");
                    _Logging.Warn(_Header + "context pack budget expired for vessel " + request.VesselId + " during graph expansion; returning search-only pack");
                }
            }
            foreach (string warning in graphExpansion.Warnings)
            {
                warnings.Add(warning);
            }

            // The files the mission names come first; ranked search evidence fills what budget is left and
            // keeps only chunks that touch a subject the mission names.
            List<string> assignedPaths = MergeManifest(
                request.AssignedPaths, ContextPackManifest.ExtractAssignedPaths(request.Goal), ContextPackManifest.MaxAssignedPaths);
            List<string> siblingPaths = MergeManifest(
                request.SiblingPaths, ContextPackManifest.ExtractSiblingPaths(request.Goal), ContextPackManifest.MaxSiblingPaths);
            ContextPackStartRefState startState = await ResolveStartRefStateAsync(request.VesselId, request.StartRef, search.Status, token).ConfigureAwait(false);
            // A report-only goal changes nothing, so the files it names are its evidence: they take the whole
            // budget, and the sibling files it cites take a larger share beside them.
            bool reportOnly = ContextPackReportOnlyGoal.IsReportOnly(request.Goal);
            ContextPackAssignedSection assignedSection = await BuildAssignedSectionAsync(
                request.VesselId, search.Status, assignedPaths, startState, tokenBudget, reportOnly, token).ConfigureAwait(false);
            int siblingCharBudget = Math.Max(2000, tokenBudget * 4) / (reportOnly ? 2 : 4);
            ContextPackSiblingSection siblingSection = await BuildSiblingSectionAsync(
                request.VesselId, request.Goal, siblingPaths, siblingCharBudget, token).ConfigureAwait(false);
            List<CodeSearchResult> relatedResults = SelectRelatedResults(search.Results, assignedSection.MatchedPaths, assignedPaths, request.Goal);

            string header = BuildContextPackHeader(request.Goal, search.Status, request.LexicalOnly, startState, assignedPaths, siblingSection, assignedSection);
            string markdown = BuildContextPackMarkdown(header, tokenBudget, assignedSection, siblingSection, relatedResults, search.Status, startState);
            if (graphExpansion.Used)
            {
                markdown = markdown.TrimEnd() + "\n\n" + graphExpansion.Markdown.TrimEnd() + "\n";
            }

            string? summarizedMarkdown = null;
            bool isSummarized = false;
            long summarizerElapsedMs = 0;

            if (_Settings.CodeIndex.UseSummarizer && _InferenceClient != null && !request.LexicalOnly && relatedResults.Count > 0 && !budgetToken.IsCancellationRequested)
            {
                string systemPrompt = "You are a codebase analyst. Given code chunks from a repository, produce a compact markdown summary for a software engineer who needs to understand the relevant patterns before making a change. Output: first a 3-5 sentence synthesis naming the key types, their responsibilities, and any important call chains. Then a bulleted file-by-file list of key types and their roles. Be concise. No introductory text. Output only the summary markdown.";
                string userMessage = "Goal: " + request.Goal + "\n\n" + markdown;
                int timeoutSeconds = _Settings.CodeIndex.SummarizerTimeoutSeconds;
                long summarizerStarted = _TimeProvider.GetTimestamp();
                try
                {
                    // Time-box the summarizer completion. A slow or hung summarizer must not consume the
                    // whole context-pack operation; on timeout we abandon the call and fall back to the raw
                    // markdown evidence. The caller token is passed through unchanged so cancellation still
                    // flows to the inference client. The delay task additionally observes the overall
                    // context-pack budget so a late-stage summarization cannot blow through the hard ceiling.
                    Task<string> completeTask = _InferenceClient.CompleteAsync(systemPrompt, userMessage, token);
                    using CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(token, budgetToken);
                    Task delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), _TimeProvider, delayCts.Token);
                    Task winner = await Task.WhenAny(completeTask, delayTask).ConfigureAwait(false);
                    if (ReferenceEquals(winner, completeTask))
                    {
                        string summary = (await completeTask.ConfigureAwait(false) ?? "").Trim();
                        if (!String.IsNullOrEmpty(summary))
                        {
                            summarizedMarkdown = summary;
                            isSummarized = true;
                        }
                    }
                    else if (budgetToken.IsCancellationRequested)
                    {
                        // The delay task observes the overall budget too; if the budget (not the per-call
                        // timeout) ended the wait, label it as a budget expiry rather than a summarizer timeout.
                        _Logging.Warn(_Header + "summarizer exceeded context-pack budget; falling back to raw context pack");
                        warnings.Add("context_pack_budget_expired: summarization exceeded " + budgetMs + "ms budget; using raw context pack");
                    }
                    else
                    {
                        _Logging.Warn(_Header + "summarizer exceeded " + timeoutSeconds + "s budget; falling back to raw context pack");
                        warnings.Add("summarizer_timeout: summarization exceeded " + timeoutSeconds + "s budget; using raw context pack");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (budgetToken.IsCancellationRequested)
                {
                    _Logging.Warn(_Header + "summarizer exceeded context-pack budget; falling back to raw context pack");
                    warnings.Add("context_pack_budget_expired: summarization exceeded " + budgetMs + "ms budget; using raw context pack");
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "summarizer failed: " + ex.Message);
                    warnings.Add("summarizer_failed: summarization raised " + ex.GetType().Name + "; using raw context pack");
                }
                finally
                {
                    summarizerElapsedMs = (long)_TimeProvider.GetElapsedTime(summarizerStarted).TotalMilliseconds;
                }
            }

            // A summarized pack keeps the header and the assigned files verbatim, so the staged file still
            // names its goal, commit and roots and still holds the files the mission must read or change.
            string verbatim = (String.IsNullOrEmpty(assignedSection.Markdown) ? "" : assignedSection.Markdown.TrimEnd() + "\n\n")
                + (String.IsNullOrEmpty(siblingSection.Markdown) ? "" : siblingSection.Markdown.TrimEnd() + "\n\n");
            string staged = isSummarized
                ? header + "\n" + (verbatim.Length == 0 ? "" : verbatim + "## Summary\n\n") + summarizedMarkdown!.Trim() + "\n"
                : markdown;
            string materializedPath = await WriteContextPackAsync(request.VesselId, staged, token).ConfigureAwait(false);

            ContextPackResponse response = new ContextPackResponse
            {
                Status = search.Status,
                Goal = request.Goal,
                Markdown = markdown,
                EstimatedTokens = EstimateTokens(markdown),
                MaterializedPath = materializedPath,
                Results = relatedResults,
                GraphIncludedFiles = graphExpansion.IncludedFiles,
                SummarizedMarkdown = summarizedMarkdown,
                IsSummarized = isSummarized
            };
            response.PrestagedFiles.Add(new PrestagedFile(materializedPath, "_briefing/context-pack.md"));
            foreach (string assignedWarning in assignedSection.Warnings)
                warnings.Add(assignedWarning);
            foreach (string siblingWarning in siblingSection.Warnings)
                warnings.Add(siblingWarning);
            foreach (string w in warnings)
                response.Warnings.Add(w);
            long totalElapsedMs = (long)_TimeProvider.GetElapsedTime(totalStarted).TotalMilliseconds;
            response.Metrics = BuildContextPackMetrics(
                response,
                graphExpansionUsed: graphExpansion.Used,
                vesselCount: 1,
                fastPackFallbackUsed: fastPackFallbackUsed,
                searchElapsedMs: searchElapsedMs,
                summarizerElapsedMs: summarizerElapsedMs,
                totalElapsedMs: totalElapsedMs);
            foreach (string assignedPath in assignedSection.MatchedPaths.Concat(siblingSection.IncludedPaths))
            {
                if (!response.Metrics.IncludedFiles.Contains(assignedPath, StringComparer.OrdinalIgnoreCase))
                    response.Metrics.IncludedFiles.Add(assignedPath);
            }
            response.Metrics.IncludedFileCount = response.Metrics.IncludedFiles.Count;
            return response;
        }

        /// <inheritdoc />
        public async Task<bool> ShouldUseFastPackAsync(string vesselId, CancellationToken token = default)
        {
            EnsureEnabled();
            if (String.IsNullOrWhiteSpace(vesselId)) throw new ArgumentNullException(nameof(vesselId));

            // Cheap status lookup only: read the persisted index metadata for the indexed file
            // count. Deliberately avoids GetStatusAsync, which can resolve/clone the repository.
            Vessel vessel = await ReadVesselOrThrowAsync(vesselId, token).ConfigureAwait(false);
            CodeIndexStatus? status = await ReadPersistedStatusAsync(vessel).ConfigureAwait(false);
            int documentCount = status?.DocumentCount ?? 0;
            return documentCount > _Settings.CodeIndex.FastPackFileThreshold;
        }

        /// <inheritdoc />
        public async Task<FleetContextPackResponse> BuildFleetContextPackAsync(FleetContextPackRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.FleetId)) throw new ArgumentNullException(nameof(request.FleetId));
            if (String.IsNullOrWhiteSpace(request.Goal)) throw new ArgumentNullException(nameof(request.Goal));

            int tokenBudget = request.TokenBudget;
            if (tokenBudget < 500) tokenBudget = 500;
            if (tokenBudget > 20000) tokenBudget = 20000;

            List<Vessel> vessels = await _Database.Vessels.EnumerateByFleetAsync(request.FleetId, token).ConfigureAwait(false);
            int vesselCount = Math.Max(1, vessels.Count);
            int perVesselBudget = Math.Max(2000, tokenBudget / vesselCount);

            StringBuilder builder = new StringBuilder();
            builder.AppendLine("# Armada Fleet Code Context Pack");
            builder.AppendLine();
            builder.AppendLine("Goal: " + request.Goal);
            builder.AppendLine();
            builder.AppendLine("FleetId: " + request.FleetId);
            builder.AppendLine();
            builder.AppendLine("This is repo discovery evidence from Armada's code index across fleet vessels. Playbooks, vessel CLAUDE.md, and project CLAUDE.md rules win on conflict.");

            List<string> warnings = new List<string>();
            List<string> includedFiles = new List<string>();
            List<string> notIndexed = new List<string>();
            int resultCount = 0;
            bool graphExpansionUsed = false;
            foreach (Vessel vessel in vessels)
            {
                try
                {
                    ContextPackRequest vesselRequest = new ContextPackRequest
                    {
                        VesselId = vessel.Id,
                        Goal = request.Goal,
                        TokenBudget = perVesselBudget,
                        MaxResults = request.MaxResultsPerVessel
                    };
                    ContextPackResponse vesselPack = await BuildContextPackAsync(vesselRequest, token).ConfigureAwait(false);
                    if (!vesselPack.Available)
                    {
                        if (String.Equals(vesselPack.UnavailableReason, CodeSearchResponse.NotIndexedReason, StringComparison.Ordinal))
                            notIndexed.Add(vessel.Id);
                        builder.AppendLine();
                        builder.AppendLine("## Vessel: " + vessel.Name);
                        builder.AppendLine();
                        builder.AppendLine("No code context: " + vesselPack.Message);
                        warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + ") " + vesselPack.UnavailableReason + ": " + vesselPack.Message);
                        continue;
                    }

                    builder.AppendLine();
                    builder.AppendLine("## Vessel: " + vessel.Name);
                    builder.AppendLine();
                    builder.AppendLine(vesselPack.Markdown.Trim());

                    resultCount += vesselPack.Metrics.ResultCount;
                    graphExpansionUsed = graphExpansionUsed || vesselPack.Metrics.GraphExpansionUsed;
                    foreach (string file in vesselPack.Metrics.IncludedFiles)
                    {
                        includedFiles.Add(vessel.Id + ":" + file);
                    }
                    foreach (string warning in vesselPack.Warnings)
                    {
                        warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + "): " + warning);
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add("vessel " + vessel.Id + " (" + vessel.Name + ") context pack failed: " + ex.Message);
                }
            }

            if (vessels.Count == 0)
            {
                builder.AppendLine();
                builder.AppendLine("No vessels were found for this fleet.");
            }

            string markdown = builder.ToString().TrimEnd() + "\n";
            string? summarizedMarkdown = null;
            bool isSummarized = false;

            if (_Settings.CodeIndex.UseSummarizer && _InferenceClient != null && vessels.Count > 0)
            {
                string systemPrompt = "You are a codebase analyst. Given code chunks from multiple repositories, produce a compact markdown summary for a software engineer who needs to understand the relevant patterns before making a change. Output: first a 3-5 sentence synthesis naming the key types, their responsibilities, and any important call chains across vessels. Then a bulleted file-by-file list of key types and their roles grouped by vessel. Be concise. No introductory text. Output only the summary markdown.";
                string userMessage = "Goal: " + request.Goal + "\n\n" + markdown;
                try
                {
                    string summary = (await _InferenceClient.CompleteAsync(systemPrompt, userMessage, token).ConfigureAwait(false) ?? "").Trim();
                    if (!String.IsNullOrEmpty(summary))
                    {
                        summarizedMarkdown = summary;
                        isSummarized = true;
                    }
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "fleet summarizer failed: " + ex.Message);
                }
            }

            string materializedPath = await WriteFleetContextPackAsync(request.FleetId, isSummarized ? summarizedMarkdown! : markdown, token).ConfigureAwait(false);

            FleetContextPackResponse response = new FleetContextPackResponse
            {
                FleetId = request.FleetId,
                Goal = request.Goal,
                Markdown = markdown,
                SummarizedMarkdown = summarizedMarkdown,
                IsSummarized = isSummarized,
                EstimatedTokens = EstimateTokens(markdown),
                MaterializedPath = materializedPath,
                Warnings = warnings,
                NotIndexedVesselIds = notIndexed
            };
            response.PrestagedFiles.Add(new PrestagedFile(materializedPath, "_briefing/context-pack.md"));
            response.Metrics = new ContextPackMetrics
            {
                ResultCount = resultCount,
                IncludedFileCount = includedFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                IncludedFiles = includedFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
                GraphExpansionUsed = graphExpansionUsed,
                WarningCount = warnings.Count,
                IsSummarized = isSummarized,
                PrestagedFileCount = response.PrestagedFiles.Count,
                EstimatedTokens = response.EstimatedTokens,
                VesselCount = vessels.Count
            };
            return response;
        }

        /// <inheritdoc />
        public async Task<CodeGraphSymbolSearchResponse> SearchSymbolsAsync(CodeGraphSymbolSearchRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Query)) throw new ArgumentNullException(nameof(request.Query));

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            int limit = ClampGraphLimit(request.Limit, _DefaultGraphSearchLimit, _MaxGraphResults);
            string query = request.Query.Trim();
            string pathPrefix = String.IsNullOrWhiteSpace(request.PathPrefix) ? "" : NormalizeRepoPath(request.PathPrefix.Trim());

            List<CodeGraphSymbolSearchResult> results = new List<CodeGraphSymbolSearchResult>();
            foreach (CodeGraphSymbolRecord symbol in context.Symbols)
            {
                if (!String.IsNullOrWhiteSpace(pathPrefix)
                    && !symbol.Path.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (request.Kind.HasValue && symbol.Kind != request.Kind.Value) continue;

                ScoredSymbolMatch match = ScoreSymbolMatch(symbol, query);
                if (match.Score <= 0) continue;
                results.Add(new CodeGraphSymbolSearchResult
                {
                    Score = match.Score,
                    MatchReason = match.Reason,
                    Symbol = symbol
                });
            }

            results = results
                .OrderByDescending(r => r.Score)
                .ThenBy(r => SelectSymbolName(r.Symbol), StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Symbol.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Symbol.StartLine)
                .Take(limit)
                .ToList();

            return new CodeGraphSymbolSearchResponse
            {
                Status = context.Status,
                Query = request.Query,
                Results = results,
                Warnings = context.Warnings
            };
        }

        /// <inheritdoc />
        public async Task<CodeGraphNeighborsResponse> GetCallersAsync(CodeGraphNeighborsRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            return await GetNeighborsAsync(request, includeCallers: true, includeCallees: false, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<CodeGraphNeighborsResponse> GetCalleesAsync(CodeGraphNeighborsRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            return await GetNeighborsAsync(request, includeCallers: false, includeCallees: true, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<CodeGraphImpactResponse> GetImpactAsync(CodeGraphImpactRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Symbol)) throw new ArgumentNullException(nameof(request.Symbol));

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            int maxDepth = ClampGraphDepth(request.MaxDepth, _DefaultImpactDepth);
            int maxResults = ClampGraphLimit(request.MaxResults, _DefaultImpactResultLimit, _MaxGraphResults);
            return ComputeImpact(context, request.Symbol, request.Direction, maxDepth, maxResults, token);
        }

        /// <inheritdoc />
        public async Task<CodeGraphAffectedTestsResponse> SuggestAffectedTestsAsync(CodeGraphAffectedTestsRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Symbol)) throw new ArgumentNullException(nameof(request.Symbol));

            int maxDepth = ClampGraphDepth(request.MaxDepth, _DefaultImpactDepth);
            int maxResults = ClampGraphLimit(request.MaxResults, _DefaultAffectedTestsLimit, _MaxGraphResults);

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            CodeGraphImpactResponse impact = ComputeImpact(
                context,
                request.Symbol,
                CodeGraphTraversalDirectionEnum.Both,
                maxDepth,
                _MaxGraphResults,
                token);

            Dictionary<string, AffectedTestAccumulator> explicitCandidates = new Dictionary<string, AffectedTestAccumulator>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, AffectedTestAccumulator> conventionCandidates = new Dictionary<string, AffectedTestAccumulator>(StringComparer.OrdinalIgnoreCase);

            foreach (CodeGraphImpactResult hit in impact.Results)
            {
                ClassifyTestSignal(hit.Symbol, out bool explicitSignal, out bool conventionSignal, out string signalReason);
                if (!explicitSignal && !conventionSignal) continue;

                AffectedTestAccumulator bucket = explicitSignal
                    ? GetOrCreateAffectedTestAccumulator(explicitCandidates, hit.Symbol.Path)
                    : GetOrCreateAffectedTestAccumulator(conventionCandidates, hit.Symbol.Path);

                bucket.Path = hit.Symbol.Path;
                bucket.Symbol = SelectSymbolName(hit.Symbol);
                bucket.IsExplicitSignal = explicitSignal || bucket.IsExplicitSignal;
                bucket.MinDepth = Math.Min(bucket.MinDepth, hit.MinDepth);
                bucket.Score = Math.Max(bucket.Score, hit.Score + (explicitSignal ? 150 : 40));
                if (bucket.Reasons.Count < 4)
                {
                    AddReason(bucket.Reasons, signalReason);
                    foreach (string reason in hit.Reasons)
                    {
                        if (bucket.Reasons.Count >= 4) break;
                        AddReason(bucket.Reasons, reason);
                    }
                }
            }

            if (explicitCandidates.Count == 0)
            {
                HashSet<string> reachablePaths = new HashSet<string>(
                    impact.Results.Select(r => r.Symbol.Path),
                    StringComparer.OrdinalIgnoreCase);

                foreach (CodeGraphSymbolRecord seed in impact.ResolvedSeedSymbols)
                {
                    string seedStem = Path.GetFileNameWithoutExtension(seed.Path) ?? "";
                    if (String.IsNullOrWhiteSpace(seedStem)) continue;

                    foreach (CodeGraphImpactResult hit in impact.Results)
                    {
                        if (!LooksLikeTestPath(hit.Symbol.Path)) continue;
                        string testStem = Path.GetFileNameWithoutExtension(hit.Symbol.Path) ?? "";
                        if (!testStem.Contains(seedStem, StringComparison.OrdinalIgnoreCase)) continue;

                        AffectedTestAccumulator bucket = GetOrCreateAffectedTestAccumulator(conventionCandidates, hit.Symbol.Path);
                        bucket.Path = hit.Symbol.Path;
                        bucket.Symbol = SelectSymbolName(hit.Symbol);
                        bucket.IsExplicitSignal = false;
                        bucket.MinDepth = Math.Min(bucket.MinDepth, hit.MinDepth);
                        bucket.Score = Math.Max(bucket.Score, hit.Score + 30);
                        AddReason(bucket.Reasons, "filename convention matched seed file stem");
                    }

                    // Also scan all symbols in the index that are not graph-reachable, so a
                    // test file that exists in symbols.jsonl but has no edge to the target symbol
                    // is still suggested when its filename stem matches the seed.
                    foreach (CodeGraphSymbolRecord sym in context.Symbols)
                    {
                        if (!LooksLikeTestPath(sym.Path)) continue;
                        if (reachablePaths.Contains(sym.Path)) continue;
                        string testStem = Path.GetFileNameWithoutExtension(sym.Path) ?? "";
                        if (!testStem.Contains(seedStem, StringComparison.OrdinalIgnoreCase)) continue;

                        AffectedTestAccumulator bucket = GetOrCreateAffectedTestAccumulator(conventionCandidates, sym.Path);
                        bucket.Path = sym.Path;
                        bucket.Symbol = SelectSymbolName(sym);
                        bucket.IsExplicitSignal = false;
                        bucket.MinDepth = Math.Min(bucket.MinDepth, Int32.MaxValue);
                        bucket.Score = Math.Max(bucket.Score, 20);
                        AddReason(bucket.Reasons, "filename convention matched seed file stem (not graph-reachable)");
                    }
                }
            }

            List<CodeGraphAffectedTestCandidate> candidates = explicitCandidates.Values
                .Concat(conventionCandidates.Values)
                .OrderByDescending(c => c.IsExplicitSignal)
                .ThenByDescending(c => c.Score)
                .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .Select(c => new CodeGraphAffectedTestCandidate
                {
                    TestPath = c.Path,
                    Symbol = c.Symbol,
                    Score = c.Score,
                    IsExplicitSignal = c.IsExplicitSignal,
                    EvidenceDepth = c.MinDepth == Int32.MaxValue ? 0 : c.MinDepth,
                    Reasons = c.Reasons.ToList()
                })
                .ToList();

            return new CodeGraphAffectedTestsResponse
            {
                Status = impact.Status,
                RequestedSymbol = request.Symbol,
                MaxDepth = maxDepth,
                ResolvedSeedSymbols = impact.ResolvedSeedSymbols,
                Candidates = candidates,
                Warnings = impact.Warnings
            };
        }

        /// <inheritdoc />
        public async Task<CodeGraphNodeResponse> GetNodeAsync(CodeGraphNodeRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Symbol)) throw new ArgumentNullException(nameof(request.Symbol));

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            List<CodeGraphSymbolRecord> resolved = ResolveSeedSymbols(context, request.Symbol, _DefaultGraphNeighborLimit);
            CodeGraphSymbolRecord? primary = resolved.FirstOrDefault();

            List<CodeGraphNeighborResult> callers = new List<CodeGraphNeighborResult>();
            List<CodeGraphNeighborResult> callees = new List<CodeGraphNeighborResult>();
            CodeGraphSourceSection? source = null;

            if (primary != null)
            {
                callers = ResolveDirectNeighbors(context, primary, includeCallers: true)
                    .OrderByDescending(r => r.Score)
                    .ThenBy(r => SelectSymbolName(r.Symbol), StringComparer.OrdinalIgnoreCase)
                    .Take(_DefaultGraphNeighborLimit)
                    .ToList();

                callees = ResolveDirectNeighbors(context, primary, includeCallers: false)
                    .OrderByDescending(r => r.Score)
                    .ThenBy(r => SelectSymbolName(r.Symbol), StringComparer.OrdinalIgnoreCase)
                    .Take(_DefaultGraphNeighborLimit)
                    .ToList();

                if (request.IncludeSource)
                {
                    source = await TryBuildSourceSectionAsync(
                        request.VesselId,
                        primary,
                        request.SourcePadding,
                        token).ConfigureAwait(false);
                }
            }

            return new CodeGraphNodeResponse
            {
                Status = context.Status,
                RequestedSymbol = request.Symbol,
                ResolvedSymbols = resolved,
                Callers = callers,
                Callees = callees,
                Source = source,
                Warnings = context.Warnings
            };
        }

        /// <inheritdoc />
        public async Task<CodeGraphFileStructureResponse> GetFileStructureAsync(CodeGraphFileStructureRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            string pathPrefix = String.IsNullOrWhiteSpace(request.PathPrefix) ? "" : NormalizeRepoPath(request.PathPrefix.Trim());
            int limit = ClampGraphLimit(request.Limit, _DefaultFileStructureLimit, _MaxGraphResults);

            List<CodeIndexRecord> records = await ReadRecordsAsync(request.VesselId, context.Status.Freshness, token).ConfigureAwait(false);
            Dictionary<string, string> languageByPath = records
                .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Language ?? "", StringComparer.OrdinalIgnoreCase);

            List<CodeGraphFileStructureEntry> files = context.Symbols
                .Where(s => String.IsNullOrWhiteSpace(pathPrefix) || s.Path.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
                .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(g => new CodeGraphFileStructureEntry
                {
                    Path = g.Key,
                    Language = languageByPath.TryGetValue(g.Key, out string? language) ? language : DetectLanguage(g.Key),
                    SymbolCount = g.Count(),
                    Symbols = request.IncludeSymbols
                        ? g.OrderBy(s => s.StartLine).ThenBy(s => SelectSymbolName(s), StringComparer.OrdinalIgnoreCase).ToList()
                        : new List<CodeGraphSymbolRecord>()
                })
                .ToList();

            return new CodeGraphFileStructureResponse
            {
                Status = context.Status,
                Files = files,
                Warnings = context.Warnings
            };
        }

        /// <inheritdoc />
        public async Task<CodeGraphExploreResponse> ExploreAsync(CodeGraphExploreRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Query)) throw new ArgumentNullException(nameof(request.Query));

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            int maxDepth = ClampGraphDepth(request.MaxDepth, _DefaultExploreDepth);
            int maxResults = ClampGraphLimit(request.MaxResults, _DefaultExploreResultLimit, _MaxGraphResults);

            List<CodeGraphSymbolRecord> seeds = ResolveSeedSymbols(context, request.Query, _DefaultGraphNeighborLimit);
            Dictionary<string, (CodeGraphSymbolRecord Symbol, double Score)> included = new Dictionary<string, (CodeGraphSymbolRecord Symbol, double Score)>(StringComparer.OrdinalIgnoreCase);

            foreach (CodeGraphSymbolRecord seed in seeds)
            {
                string key = BuildSymbolKey(seed);
                if (!String.IsNullOrWhiteSpace(key)) included[key] = (seed, 500);
            }

            CodeGraphImpactResponse impact = ComputeImpact(context, request.Query, CodeGraphTraversalDirectionEnum.Both, maxDepth, maxResults, token);
            foreach (CodeGraphImpactResult result in impact.Results)
            {
                string key = BuildSymbolKey(result.Symbol);
                if (String.IsNullOrWhiteSpace(key)) continue;
                if (!included.TryGetValue(key, out (CodeGraphSymbolRecord Symbol, double Score) existing) || result.Score > existing.Score)
                {
                    included[key] = (result.Symbol, result.Score);
                }
            }

            List<(CodeGraphSymbolRecord Symbol, double Score)> orderedSymbols = included.Values
                .OrderByDescending(v => v.Score)
                .ThenBy(v => SelectSymbolName(v.Symbol), StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .ToList();

            HashSet<string> includedKeys = new HashSet<string>(
                orderedSymbols.Select(v => BuildSymbolKey(v.Symbol)).Where(k => !String.IsNullOrWhiteSpace(k)),
                StringComparer.OrdinalIgnoreCase);

            List<CodeGraphEdgeRecord> relationships = context.Edges
                .Where(e => EdgeEndpointsIncluded(context, e, includedKeys))
                .OrderBy(e => e.SourcePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.SourceLine)
                .Take(_MaxGraphResults)
                .ToList();

            List<CodeGraphExploreFile> files = new List<CodeGraphExploreFile>();
            foreach (IGrouping<string, (CodeGraphSymbolRecord Symbol, double Score)> group in orderedSymbols.GroupBy(v => v.Symbol.Path, StringComparer.OrdinalIgnoreCase))
            {
                CodeGraphExploreFile file = new CodeGraphExploreFile
                {
                    Path = group.Key,
                    Score = group.Max(v => v.Score),
                    Symbols = group.Select(v => v.Symbol)
                        .OrderBy(s => s.StartLine)
                        .ThenBy(s => SelectSymbolName(s), StringComparer.OrdinalIgnoreCase)
                        .ToList()
                };

                if (request.IncludeSource)
                {
                    foreach (CodeGraphSymbolRecord symbol in file.Symbols.Take(4))
                    {
                        CodeGraphSourceSection? section = await TryBuildSourceSectionAsync(request.VesselId, symbol, 1, token).ConfigureAwait(false);
                        if (section != null && file.SourceSections.All(s => s.StartLine != section.StartLine || s.EndLine != section.EndLine))
                        {
                            file.SourceSections.Add(section);
                        }
                    }
                }

                files.Add(file);
            }

            return new CodeGraphExploreResponse
            {
                Status = context.Status,
                Query = request.Query,
                ResolvedSeedSymbols = seeds,
                Files = files.OrderByDescending(f => f.Score).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(),
                Relationships = relationships,
                Warnings = context.Warnings
            };
        }

        /// <inheritdoc />
        public async Task WarmBaselineCacheAsync(string vesselId, CancellationToken token = default)
        {
            EnsureEnabled();
            if (String.IsNullOrWhiteSpace(vesselId)) throw new ArgumentNullException(nameof(vesselId));

            if (!HasIndexStatus(vesselId))
            {
                _Logging.Info(_Header + "skipping baseline cache warm-up for vessel " + vesselId + ": " + CodeSearchResponse.NotIndexedReason);
                return;
            }

            CodeIndexStatus status = await GetStatusAsync(vesselId, token).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(status.IndexedCommitSha))
            {
                _Logging.Warn(_Header + "skipping baseline cache warm-up for vessel " + vesselId + ": no indexed commit SHA available");
                return;
            }

            string cacheKey = status.IndexedCommitSha!;
            string cacheDir = GetBaselineCacheDirectory(vesselId);
            string metadataPath = Path.Combine(cacheDir, "baseline-metadata.json");

            bool cacheExists = false;
            if (File.Exists(metadataPath))
            {
                try
                {
                    string existingJson = await File.ReadAllTextAsync(metadataPath, token).ConfigureAwait(false);
                    BaselineCacheMetadata? existing = JsonSerializer.Deserialize<BaselineCacheMetadata>(existingJson, _JsonOptions);
                    if (existing != null
                        && String.Equals(existing.IndexedCommitSha, cacheKey, StringComparison.OrdinalIgnoreCase)
                        && !String.IsNullOrWhiteSpace(existing.MaterializedPath)
                        && File.Exists(existing.MaterializedPath))
                    {
                        cacheExists = true;
                    }
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not read baseline cache metadata for vessel " + vesselId + ": " + ex.Message);
                }
            }

            if (cacheExists) return;

            _Logging.Info(_Header + "warming baseline context-pack cache for vessel " + vesselId + " at commit " + cacheKey);

            ContextPackRequest baselineRequest = new ContextPackRequest
            {
                VesselId = vesselId,
                Goal = "codebase architecture key types and responsibilities",
                TokenBudget = 6000
            };

            ContextPackResponse pack = await BuildContextPackAsync(baselineRequest, token).ConfigureAwait(false);

            Directory.CreateDirectory(cacheDir);
            string packPath = Path.Combine(cacheDir, "baseline-pack.md");
            await File.WriteAllTextAsync(packPath, pack.Markdown, new UTF8Encoding(false), token).ConfigureAwait(false);

            BaselineCacheMetadata metadata = new BaselineCacheMetadata
            {
                IndexedCommitSha = cacheKey,
                MaterializedPath = packPath,
                CachedAtUtc = DateTime.UtcNow,
                EstimatedTokens = pack.EstimatedTokens,
                IsSummarized = pack.IsSummarized
            };
            string metadataJson = JsonSerializer.Serialize(metadata, _JsonOptions);
            await File.WriteAllTextAsync(metadataPath, metadataJson, new UTF8Encoding(false), token).ConfigureAwait(false);

            _Logging.Info(_Header + "baseline context-pack cache warmed for vessel " + vesselId + " (" + pack.EstimatedTokens + " estimated tokens)");
        }

        /// <inheritdoc />
        public async Task<ContextPackResponse?> TryGetCachedContextPackAsync(ContextPackRequest request, CancellationToken token = default)
        {
            EnsureEnabled();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (!HasIndexStatus(request.VesselId)) return null;

            CodeIndexStatus status = await GetStatusAsync(request.VesselId, token).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(status.IndexedCommitSha)) return null;

            string cacheKey = status.IndexedCommitSha!;
            string cacheDir = GetBaselineCacheDirectory(request.VesselId);
            string metadataPath = Path.Combine(cacheDir, "baseline-metadata.json");

            if (!File.Exists(metadataPath)) return null;

            BaselineCacheMetadata? metadata = null;
            try
            {
                string metadataJson = await File.ReadAllTextAsync(metadataPath, token).ConfigureAwait(false);
                metadata = JsonSerializer.Deserialize<BaselineCacheMetadata>(metadataJson, _JsonOptions);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read baseline cache metadata for vessel " + request.VesselId + ": " + ex.Message);
                return null;
            }

            if (metadata == null
                || !String.Equals(metadata.IndexedCommitSha, cacheKey, StringComparison.OrdinalIgnoreCase)
                || String.IsNullOrWhiteSpace(metadata.MaterializedPath)
                || !File.Exists(metadata.MaterializedPath))
            {
                return null;
            }

            string markdown = "";
            try
            {
                markdown = await File.ReadAllTextAsync(metadata.MaterializedPath, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read cached baseline pack for vessel " + request.VesselId + ": " + ex.Message);
                return null;
            }

            ContextPackResponse response = new ContextPackResponse
            {
                Status = status,
                Goal = request.Goal,
                Markdown = markdown,
                EstimatedTokens = metadata.EstimatedTokens > 0 ? metadata.EstimatedTokens : EstimateTokens(markdown),
                MaterializedPath = metadata.MaterializedPath,
                IsSummarized = metadata.IsSummarized
            };
            response.PrestagedFiles.Add(new PrestagedFile(metadata.MaterializedPath, "_briefing/context-pack.md"));
            response.Metrics = new ContextPackMetrics
            {
                ResultCount = 0,
                IncludedFileCount = 0,
                GraphExpansionUsed = false,
                WarningCount = 0,
                IsSummarized = metadata.IsSummarized,
                PrestagedFileCount = 1,
                EstimatedTokens = response.EstimatedTokens,
                VesselCount = 1,
                CacheHit = true,
                CacheKey = cacheKey
            };
            return response;
        }

        #endregion

        #region Private-Methods

        private void EnsureEnabled()
        {
            if (!_Settings.CodeIndex.Enabled)
                throw new InvalidOperationException("Code indexing is disabled.");
        }

        private async Task<Vessel> ReadVesselOrThrowAsync(string vesselId, CancellationToken token)
        {
            Vessel? vessel = await _Database.Vessels.ReadAsync(vesselId, token).ConfigureAwait(false);
            if (vessel == null) throw new InvalidOperationException("Vessel not found: " + vesselId);
            return vessel;
        }

        private async Task<CodeIndexStatus> LoadReadOnlyStatusAsync(string vesselId, CancellationToken token)
        {
            Vessel vessel = await ReadVesselOrThrowAsync(vesselId, token).ConfigureAwait(false);
            CodeIndexStatus status = await ReadPersistedStatusAsync(vessel).ConfigureAwait(false)
                ?? BuildMissingStatus(vessel);
            status.IndexDirectory = GetVesselIndexDirectory(vessel.Id);
            // Deliberately omit TryResolveCurrentCommitAsync: graph queries must not clone or mutate vessel state.
            // Freshness is derived from persisted metadata only; CurrentCommitSha stays null.
            status.Freshness = ResolveFreshness(status);
            ApplyActiveUpdateStatus(status);
            return status;
        }

        private CodeGraphImpactResponse ComputeImpact(
            GraphQueryContext context,
            string symbol,
            CodeGraphTraversalDirectionEnum direction,
            int maxDepth,
            int maxResults,
            CancellationToken token = default)
        {
            List<CodeGraphSymbolRecord> seeds = ResolveSeedSymbols(context, symbol, _DefaultGraphNeighborLimit);

            Dictionary<string, ImpactAccumulator> accumulators = new Dictionary<string, ImpactAccumulator>(StringComparer.OrdinalIgnoreCase);
            Queue<GraphTraversalStep> queue = new Queue<GraphTraversalStep>();
            Dictionary<string, int> minDepthByNode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (CodeGraphSymbolRecord seed in seeds)
            {
                string seedKey = BuildSymbolKey(seed);
                if (String.IsNullOrWhiteSpace(seedKey)) continue;
                minDepthByNode[seedKey] = 0;
                queue.Enqueue(new GraphTraversalStep(seed, 0));
            }

            int expansions = 0;
            int maxExpansions = Math.Max(20000, maxResults * 200);

            while (queue.Count > 0)
            {
                // Cooperative cancellation so a budget-expired (or caller-cancelled) context-pack build
                // can abort a deep graph traversal instead of running the full expansion budget.
                token.ThrowIfCancellationRequested();

                GraphTraversalStep current = queue.Dequeue();
                if (current.Depth >= maxDepth) continue;

                // Hard backstop so a pathological graph can never run away.
                if (++expansions > maxExpansions)
                {
                    _Logging.Warn(_Header + "graph traversal expansion budget (" + maxExpansions + ") exceeded for seed symbol '" + symbol + "'; truncating impact traversal to bound memory");
                    break;
                }

                List<GraphEdgeHop> hops = ResolveTraversalHops(context, current.Symbol, direction);
                foreach (GraphEdgeHop hop in hops)
                {
                    string hopKey = BuildSymbolKey(hop.Symbol);
                    if (String.IsNullOrWhiteSpace(hopKey)) continue;

                    int nextDepth = current.Depth + 1;
                    // Visited-set: skip when this node was already reached at an equal-or-shallower
                    // depth. Only re-expand on a strictly shorter path (existingDepth > nextDepth),
                    // which is bounded (a node's recorded depth only decreases). The previous '<'
                    // let nodes re-enqueue at equal depth -> exponential PATH (not node) enumeration
                    // on cyclic/dense graphs, the 10GB+ String blow-up.
                    if (minDepthByNode.TryGetValue(hopKey, out int existingDepth) && existingDepth <= nextDepth)
                    {
                        continue;
                    }
                    minDepthByNode[hopKey] = nextDepth;

                    ImpactAccumulator accumulator = GetOrCreateImpactAccumulator(accumulators, hop.Symbol);
                    accumulator.MinDepth = Math.Min(accumulator.MinDepth, nextDepth);
                    accumulator.HitCount++;
                    accumulator.Score = Math.Max(accumulator.Score, ScoreTraversalDepth(nextDepth) + hop.WeightBoost);
                    if (accumulator.Reasons.Count < 3 && !accumulator.Reasons.Contains(hop.Reason, StringComparer.OrdinalIgnoreCase))
                    {
                        accumulator.Reasons.Add(hop.Reason);
                    }

                    queue.Enqueue(new GraphTraversalStep(hop.Symbol, nextDepth));
                }
            }

            List<CodeGraphImpactResult> results = accumulators.Values
                .OrderByDescending(a => a.Score)
                .ThenBy(a => a.MinDepth)
                .ThenBy(a => SelectSymbolName(a.Symbol), StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.Symbol.Path, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .Select(a => new CodeGraphImpactResult
                {
                    Score = a.Score,
                    MinDepth = a.MinDepth == Int32.MaxValue ? 0 : a.MinDepth,
                    HitCount = a.HitCount,
                    Symbol = a.Symbol,
                    Reasons = a.Reasons.ToList()
                })
                .ToList();

            return new CodeGraphImpactResponse
            {
                Status = context.Status,
                RequestedSymbol = symbol,
                Direction = direction,
                MaxDepth = maxDepth,
                ResolvedSeedSymbols = seeds,
                Results = results,
                Warnings = context.Warnings
            };
        }

        private static CodeDuplicateReport UnavailableDuplicateReport(string vesselId, string reason, string message, CodeIndexStatus? status)
        {
            return new CodeDuplicateReport
            {
                VesselId = vesselId,
                Available = false,
                UnavailableReason = reason,
                Message = message,
                Freshness = status?.Freshness ?? "Missing",
                IndexedCommitSha = status?.IndexedCommitSha
            };
        }

        private CodeIndexStatus BuildMissingStatus(Vessel vessel)
        {
            return new CodeIndexStatus
            {
                VesselId = vessel.Id,
                VesselName = vessel.Name,
                DefaultBranch = vessel.DefaultBranch,
                Freshness = "Missing",
                IndexDirectory = GetVesselIndexDirectory(vessel.Id)
            };
        }

        private static string BuildNotIndexedMessage(Vessel vessel)
        {
            return "Vessel " + vessel.Id + " (" + vessel.Name + ") has no code index, so no code was searched. "
                + "Only an explicit index update (armada_index_update) indexes a vessel.";
        }

        /// <summary>
        /// The context pack for a vessel with no code index: no search, no staged file, and a named
        /// reason, so a dispatch proceeds without code context and records why.
        /// </summary>
        private ContextPackResponse BuildNotIndexedContextPack(Vessel vessel, string goal)
        {
            string message = BuildNotIndexedMessage(vessel);
            _Logging.Info(_Header + "context pack for vessel " + vessel.Id + " has no code context: " + CodeSearchResponse.NotIndexedReason);
            ContextPackResponse response = new ContextPackResponse
            {
                Status = BuildMissingStatus(vessel),
                Goal = goal,
                Available = false,
                UnavailableReason = CodeSearchResponse.NotIndexedReason,
                Message = message
            };
            response.Warnings.Add(CodeSearchResponse.NotIndexedReason + ": " + message);
            response.Metrics = new ContextPackMetrics
            {
                WarningCount = response.Warnings.Count,
                VesselCount = 1
            };
            return response;
        }

        private string ResolveFreshness(CodeIndexStatus status)
        {
            if (!String.IsNullOrEmpty(status.LastError)) return "Error";
            if (String.IsNullOrEmpty(status.IndexedCommitSha)) return "Missing";
            if (String.IsNullOrEmpty(status.CurrentCommitSha)) return status.Freshness;
            return String.Equals(status.IndexedCommitSha, status.CurrentCommitSha, StringComparison.OrdinalIgnoreCase)
                ? "Fresh"
                : "Stale";
        }

        private static void ApplyActiveUpdateStatus(CodeIndexStatus status)
        {
            if (status == null) return;

            if (_ActiveUpdates.TryGetValue(status.VesselId, out CodeIndexActiveUpdate? active))
            {
                status.UpdateInProgress = true;
                status.UpdateStartedUtc = active.StartedUtc;
                status.UpdateHeartbeatUtc = active.HeartbeatUtc;
                status.LastEmbeddingBatchUtc = active.LastEmbeddingBatchUtc;
                status.UpdateStage = active.Stage;
                status.UpdateProgressDone = active.ProgressDone;
                status.ChunksEmbeddedSinceStart = String.Equals(active.Stage, "embedding chunks", StringComparison.OrdinalIgnoreCase)
                    ? active.ProgressDone
                    : null;
                status.UpdateProgressTotal = active.ProgressTotal;
                status.UpdateProgressPercent = active.ProgressTotal.HasValue && active.ProgressTotal.Value > 0 && active.ProgressDone.HasValue
                    ? Math.Round((double)active.ProgressDone.Value / active.ProgressTotal.Value * 100d, 2)
                    : null;
                status.Freshness = "Updating";
                return;
            }

            status.UpdateInProgress = false;
            status.UpdateStartedUtc = null;
            status.UpdateHeartbeatUtc = null;
            status.LastEmbeddingBatchUtc = null;
            status.UpdateStage = null;
            status.UpdateProgressDone = null;
            status.ChunksEmbeddedSinceStart = null;
            status.UpdateProgressTotal = null;
            status.UpdateProgressPercent = null;
        }

        private static string BuildUpdateInProgressMessage(CodeIndexStatus status)
        {
            string vesselName = String.IsNullOrWhiteSpace(status.VesselName) ? status.VesselId : status.VesselName;
            string started = status.UpdateStartedUtc.HasValue ? status.UpdateStartedUtc.Value.ToString("o") : "unknown time";
            string heartbeat = status.UpdateHeartbeatUtc.HasValue ? status.UpdateHeartbeatUtc.Value.ToString("o") : "unknown heartbeat";
            string stage = String.IsNullOrWhiteSpace(status.UpdateStage) ? "unknown stage" : status.UpdateStage!;
            return "Code index update already in progress for vessel " + status.VesselId + " (" + vesselName + ") since " + started + "; stage " + stage + "; heartbeat " + heartbeat + ".";
        }

        private async Task<CodeIndexStatus?> ReadPersistedStatusAsync(Vessel vessel)
        {
            string path = GetStatusPath(vessel.Id);
            if (!File.Exists(path)) return null;

            string json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            CodeIndexStatus? status = JsonSerializer.Deserialize<CodeIndexStatus>(json, _JsonOptions);
            if (status == null) return null;
            status.VesselId = vessel.Id;
            status.VesselName = vessel.Name;
            status.DefaultBranch = vessel.DefaultBranch;
            return status;
        }

        private async Task WriteStatusAsync(string vesselIndexDirectory, CodeIndexStatus status, CancellationToken token)
        {
            Directory.CreateDirectory(vesselIndexDirectory);
            string statusJson = JsonSerializer.Serialize(status, _JsonOptions);
            await File.WriteAllTextAsync(Path.Combine(vesselIndexDirectory, "metadata.json"), statusJson, token).ConfigureAwait(false);
        }

        private async Task WriteIndexAsync(string vesselIndexDirectory, CodeIndexStatus status, List<CodeIndexRecord> records, CancellationToken token)
        {
            await WriteStatusAsync(vesselIndexDirectory, status, token).ConfigureAwait(false);

            string chunksPath = Path.Combine(vesselIndexDirectory, "chunks.jsonl");
            using (FileStream stream = new FileStream(chunksPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                foreach (CodeIndexRecord record in records)
                {
                    string json = JsonSerializer.Serialize(record, _JsonOptions);
                    await writer.WriteLineAsync(json.AsMemory(), token).ConfigureAwait(false);
                }
            }
        }

        private async Task WriteGraphSidecarsAsync(
            string vesselIndexDirectory,
            string vesselId,
            string commitSha,
            string tempDirectory,
            List<CodeIndexRecord> records,
            CancellationToken token)
        {
            List<CodeGraphSymbolRecord> allSymbols = new List<CodeGraphSymbolRecord>();
            List<CodeGraphEdgeRecord> allEdges = new List<CodeGraphEdgeRecord>();

            // Process each unique graph-supported source file represented in the chunk records.
            HashSet<string> processedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (CodeIndexRecord record in records)
            {
                if (!PolyglotSymbolExtractor.SupportsLanguage(record.Language)) continue;
                if (!processedPaths.Add(record.Path)) continue;

                string absolutePath = Path.Combine(tempDirectory, record.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(absolutePath)) continue;

                string source;
                try
                {
                    source = File.ReadAllText(absolutePath, System.Text.Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "graph extraction: failed to read " + record.Path + ": " + ex.Message);
                    continue;
                }

                try
                {
                    List<CodeGraphSymbolRecord> fileSymbols;
                    List<CodeGraphEdgeRecord> fileEdges;
                    _SymbolExtractor.Extract(vesselId, commitSha, record.Path, record.ContentHash, record.Language, source, out fileSymbols, out fileEdges);
                    allSymbols.AddRange(fileSymbols);
                    allEdges.AddRange(fileEdges);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "graph extraction: failed to extract symbols from " + record.Path + ": " + ex.Message);
                }
            }

            await WriteJsonlFileAsync(Path.Combine(vesselIndexDirectory, "symbols.jsonl"), allSymbols, token).ConfigureAwait(false);
            await WriteJsonlFileAsync(Path.Combine(vesselIndexDirectory, "edges.jsonl"), allEdges, token).ConfigureAwait(false);

            _Logging.Info(_Header + "graph sidecars written: " + allSymbols.Count + " symbols, " + allEdges.Count + " edges");
        }

        private async Task WriteJsonlFileAsync<T>(string path, List<T> items, CancellationToken token)
        {
            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
            {
                foreach (T item in items)
                {
                    string json = JsonSerializer.Serialize(item, _JsonOptions);
                    await writer.WriteLineAsync(json.AsMemory(), token).ConfigureAwait(false);
                }
            }
        }

        private async Task<List<CodeIndexRecord>> ReadRecordsAsync(string vesselId, string freshness, CancellationToken token)
        {
            string chunksPath = GetChunksPath(vesselId);
            if (!File.Exists(chunksPath)) return new List<CodeIndexRecord>();

            List<CodeIndexRecord> records = new List<CodeIndexRecord>();
            using (FileStream stream = new FileStream(chunksPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                string? line;
                while ((line = await reader.ReadLineAsync(token).ConfigureAwait(false)) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    CodeIndexRecord? record = JsonSerializer.Deserialize<CodeIndexRecord>(line, _JsonOptions);
                    if (record == null) continue;
                    record.Freshness = freshness;
                    records.Add(record);
                }
            }

            return records;
        }

        /// <summary>
        /// Read the vessel index without its embedding vectors. The parsed projection is kept per
        /// vessel and reused while the chunk file keeps the same length and write time; an index
        /// update replaces the file, so the next search reads the new content. Only the most
        /// recently searched vessels are kept. The returned list is shared and must not be changed.
        /// </summary>
        private async Task<List<CodeIndexRecord>> ReadLexicalRecordsAsync(string vesselId, CancellationToken token)
        {
            FileInfo file = new FileInfo(GetChunksPath(vesselId));
            if (!file.Exists)
            {
                _LexicalRecordCache.TryRemove(vesselId, out _);
                return new List<CodeIndexRecord>();
            }

            long length = file.Length;
            DateTime writtenUtc = file.LastWriteTimeUtc;
            DateTime nowUtc = _TimeProvider.GetUtcNow().UtcDateTime;
            if (_LexicalRecordCache.TryGetValue(vesselId, out LexicalRecordCacheEntry? cached)
                && cached.Length == length
                && cached.LastWriteUtc == writtenUtc)
            {
                cached.LastUsedUtc = nowUtc;
                return cached.Records;
            }

            List<CodeIndexRecord> records = new List<CodeIndexRecord>();
            using (FileStream stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                string? line;
                while ((line = await reader.ReadLineAsync(token).ConfigureAwait(false)) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    LexicalCodeIndexRecord? record = JsonSerializer.Deserialize<LexicalCodeIndexRecord>(line, _JsonOptions);
                    if (record == null) continue;
                    records.Add(new CodeIndexRecord
                    {
                        VesselId = record.VesselId,
                        Path = record.Path,
                        CommitSha = record.CommitSha,
                        ContentHash = record.ContentHash,
                        Language = record.Language,
                        StartLine = record.StartLine,
                        EndLine = record.EndLine,
                        IndexedAtUtc = record.IndexedAtUtc,
                        IsReferenceOnly = record.IsReferenceOnly,
                        Content = record.Content
                    });
                }
            }

            _LexicalRecordCache[vesselId] = new LexicalRecordCacheEntry
            {
                Length = length,
                LastWriteUtc = writtenUtc,
                LastUsedUtc = nowUtc,
                Records = records
            };
            TrimLexicalRecordCache();
            return records;
        }

        private void TrimLexicalRecordCache()
        {
            lock (_LexicalRecordCacheTrimLock)
            {
                while (_LexicalRecordCache.Count > _LexicalRecordCacheVesselLimit)
                {
                    KeyValuePair<string, LexicalRecordCacheEntry> oldest = _LexicalRecordCache.OrderBy(entry => entry.Value.LastUsedUtc).First();
                    _LexicalRecordCache.TryRemove(oldest.Key, out _);
                }
            }
        }

        private async Task WriteSignaturesAsync(string vesselId, List<FileSignatureRecord> signatures, CancellationToken token)
        {
            string signaturesPath = GetSignaturesPath(vesselId);
            string? directory = Path.GetDirectoryName(signaturesPath);
            if (!String.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using (FileStream stream = new FileStream(signaturesPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                foreach (FileSignatureRecord signature in signatures)
                {
                    string json = JsonSerializer.Serialize(signature, _JsonOptions);
                    await writer.WriteLineAsync(json.AsMemory(), token).ConfigureAwait(false);
                }
            }
        }

        private async Task<List<FileSignatureRecord>> ReadSignaturesAsync(string vesselId, CancellationToken token)
        {
            string signaturesPath = GetSignaturesPath(vesselId);
            if (!File.Exists(signaturesPath)) return new List<FileSignatureRecord>();

            List<FileSignatureRecord> signatures = new List<FileSignatureRecord>();
            using (FileStream stream = new FileStream(signaturesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                string? line;
                while ((line = await reader.ReadLineAsync(token).ConfigureAwait(false)) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    FileSignatureRecord? record = JsonSerializer.Deserialize<FileSignatureRecord>(line, _JsonOptions);
                    if (record == null) continue;
                    signatures.Add(record);
                }
            }

            return signatures;
        }

        private async Task<CodeGraphNeighborsResponse> GetNeighborsAsync(
            CodeGraphNeighborsRequest request,
            bool includeCallers,
            bool includeCallees,
            CancellationToken token)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.VesselId)) throw new ArgumentNullException(nameof(request.VesselId));
            if (String.IsNullOrWhiteSpace(request.Symbol)) throw new ArgumentNullException(nameof(request.Symbol));

            GraphQueryContext context = await LoadGraphQueryContextAsync(request.VesselId, token).ConfigureAwait(false);
            int limit = ClampGraphLimit(request.Limit, _DefaultGraphNeighborLimit, _MaxGraphResults);
            List<CodeGraphSymbolRecord> seeds = ResolveSeedSymbols(context, request.Symbol, _DefaultGraphNeighborLimit);

            Dictionary<string, CodeGraphNeighborResult> resultsByKey = new Dictionary<string, CodeGraphNeighborResult>(StringComparer.OrdinalIgnoreCase);

            foreach (CodeGraphSymbolRecord seed in seeds)
            {
                if (includeCallers)
                {
                    foreach (CodeGraphNeighborResult caller in ResolveDirectNeighbors(context, seed, includeCallers: true))
                    {
                        string key = BuildSymbolKey(caller.Symbol);
                        if (String.IsNullOrWhiteSpace(key)) continue;
                        if (!resultsByKey.TryGetValue(key, out CodeGraphNeighborResult? existing))
                        {
                            resultsByKey[key] = caller;
                            continue;
                        }

                        if (caller.Score > existing.Score)
                        {
                            resultsByKey[key] = caller;
                        }
                    }
                }

                if (includeCallees)
                {
                    foreach (CodeGraphNeighborResult callee in ResolveDirectNeighbors(context, seed, includeCallers: false))
                    {
                        string key = BuildSymbolKey(callee.Symbol);
                        if (String.IsNullOrWhiteSpace(key)) continue;
                        if (!resultsByKey.TryGetValue(key, out CodeGraphNeighborResult? existing))
                        {
                            resultsByKey[key] = callee;
                            continue;
                        }

                        if (callee.Score > existing.Score)
                        {
                            resultsByKey[key] = callee;
                        }
                    }
                }
            }

            List<CodeGraphNeighborResult> ordered = resultsByKey.Values
                .OrderByDescending(r => r.Score)
                .ThenBy(r => SelectSymbolName(r.Symbol), StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Symbol.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Symbol.StartLine)
                .Take(limit)
                .ToList();

            return new CodeGraphNeighborsResponse
            {
                Status = context.Status,
                RequestedSymbol = request.Symbol,
                ResolvedSeedSymbols = seeds,
                Results = ordered,
                Warnings = context.Warnings
            };
        }

        private async Task<GraphQueryContext> LoadGraphQueryContextAsync(string vesselId, CancellationToken token)
        {
            CodeIndexStatus status = await LoadReadOnlyStatusAsync(vesselId, token).ConfigureAwait(false);
            List<string> warnings = new List<string>();
            if (!String.Equals(status.Freshness, "Fresh", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("index freshness is " + status.Freshness);
            }

            string vesselDirectory = GetVesselIndexDirectory(vesselId);
            string symbolsPath = Path.Combine(vesselDirectory, "symbols.jsonl");
            string edgesPath = Path.Combine(vesselDirectory, "edges.jsonl");

            if (!File.Exists(symbolsPath)) warnings.Add("graph symbols sidecar missing: symbols.jsonl");
            if (!File.Exists(edgesPath)) warnings.Add("graph edges sidecar missing: edges.jsonl");

            List<CodeGraphSymbolRecord> symbols = await ReadJsonlRecordsAsync<CodeGraphSymbolRecord>(symbolsPath, token).ConfigureAwait(false);
            List<CodeGraphEdgeRecord> edges = await ReadJsonlRecordsAsync<CodeGraphEdgeRecord>(edgesPath, token).ConfigureAwait(false);

            symbols = symbols
                .Where(s => String.IsNullOrWhiteSpace(s.VesselId) || String.Equals(s.VesselId, vesselId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            edges = edges
                .Where(e => String.IsNullOrWhiteSpace(e.VesselId) || String.Equals(e.VesselId, vesselId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (symbols.Count == 0) warnings.Add("graph symbols sidecar is empty");
            if (edges.Count == 0) warnings.Add("graph edges sidecar is empty");

            if (!String.IsNullOrWhiteSpace(status.IndexedCommitSha))
            {
                bool mismatchedSymbolCommit = symbols.Any(s =>
                    !String.IsNullOrWhiteSpace(s.CommitSha)
                    && !String.Equals(s.CommitSha, status.IndexedCommitSha, StringComparison.OrdinalIgnoreCase));
                if (mismatchedSymbolCommit)
                {
                    warnings.Add("graph symbols sidecar commit does not match metadata indexed commit");
                }

                bool mismatchedEdgeCommit = edges.Any(e =>
                    !String.IsNullOrWhiteSpace(e.CommitSha)
                    && !String.Equals(e.CommitSha, status.IndexedCommitSha, StringComparison.OrdinalIgnoreCase));
                if (mismatchedEdgeCommit)
                {
                    warnings.Add("graph edges sidecar commit does not match metadata indexed commit");
                }
            }

            Dictionary<string, List<CodeGraphSymbolRecord>> symbolLookup = new Dictionary<string, List<CodeGraphSymbolRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeGraphSymbolRecord symbol in symbols)
            {
                AddSymbolLookup(symbolLookup, symbol.QualifiedName, symbol);
                AddSymbolLookup(symbolLookup, symbol.SimpleName, symbol);
            }

            Dictionary<string, List<CodeGraphEdgeRecord>> edgesBySourceEndpoint = new Dictionary<string, List<CodeGraphEdgeRecord>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<CodeGraphEdgeRecord>> edgesByTargetEndpoint = new Dictionary<string, List<CodeGraphEdgeRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeGraphEdgeRecord edge in edges)
            {
                AddEdgeLookup(edgesBySourceEndpoint, edge.SourceSymbol, edge);
                AddEdgeLookup(edgesByTargetEndpoint, edge.TargetSymbol, edge);
            }

            return new GraphQueryContext(status, symbols, edges, symbolLookup, edgesBySourceEndpoint, edgesByTargetEndpoint, warnings);
        }

        private async Task<List<T>> ReadJsonlRecordsAsync<T>(string path, CancellationToken token)
        {
            if (!File.Exists(path)) return new List<T>();

            List<T> records = new List<T>();
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                string? line;
                while ((line = await reader.ReadLineAsync(token).ConfigureAwait(false)) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    T? record = JsonSerializer.Deserialize<T>(line, _JsonOptions);
                    if (record == null) continue;
                    records.Add(record);
                }
            }

            return records;
        }

        private static void AddSymbolLookup(Dictionary<string, List<CodeGraphSymbolRecord>> lookup, string key, CodeGraphSymbolRecord symbol)
        {
            if (String.IsNullOrWhiteSpace(key)) return;
            if (!lookup.TryGetValue(key, out List<CodeGraphSymbolRecord>? bucket))
            {
                bucket = new List<CodeGraphSymbolRecord>();
                lookup[key] = bucket;
            }
            bucket.Add(symbol);
        }

        private static void AddEdgeLookup(Dictionary<string, List<CodeGraphEdgeRecord>> lookup, string endpoint, CodeGraphEdgeRecord edge)
        {
            string key = NormalizeGraphEndpoint(endpoint);
            if (String.IsNullOrWhiteSpace(key)) return;
            if (!lookup.TryGetValue(key, out List<CodeGraphEdgeRecord>? bucket))
            {
                bucket = new List<CodeGraphEdgeRecord>();
                lookup[key] = bucket;
            }
            bucket.Add(edge);
        }

        private static List<CodeGraphSymbolRecord> ResolveSeedSymbols(GraphQueryContext context, string symbolQuery, int maxSeeds)
        {
            if (String.IsNullOrWhiteSpace(symbolQuery)) return new List<CodeGraphSymbolRecord>();
            int seedLimit = ClampGraphLimit(maxSeeds, _DefaultGraphNeighborLimit, _MaxGraphResults);
            string query = symbolQuery.Trim();

            List<(CodeGraphSymbolRecord Symbol, double Score)> scored = new List<(CodeGraphSymbolRecord Symbol, double Score)>();
            foreach (CodeGraphSymbolRecord symbol in context.Symbols)
            {
                ScoredSymbolMatch match = ScoreSymbolMatch(symbol, query);
                if (match.Score <= 0) continue;
                scored.Add((symbol, match.Score));
            }

            return scored
                .OrderByDescending(s => s.Score)
                .ThenBy(s => SelectSymbolName(s.Symbol), StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Symbol.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Symbol.StartLine)
                .Take(seedLimit)
                .Select(s => s.Symbol)
                .ToList();
        }

        private static ScoredSymbolMatch ScoreSymbolMatch(CodeGraphSymbolRecord symbol, string query)
        {
            string qualified = symbol.QualifiedName ?? "";
            string simple = symbol.SimpleName ?? "";
            if (String.IsNullOrWhiteSpace(query)) return new ScoredSymbolMatch(0, "");

            if (!String.IsNullOrWhiteSpace(qualified) && String.Equals(qualified, query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(120, "exact qualified symbol match");
            if (!String.IsNullOrWhiteSpace(simple) && String.Equals(simple, query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(110, "exact simple symbol match");
            if (!String.IsNullOrWhiteSpace(qualified) && qualified.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(95, "qualified symbol prefix match");
            if (!String.IsNullOrWhiteSpace(simple) && simple.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(85, "simple symbol prefix match");
            if (!String.IsNullOrWhiteSpace(qualified) && qualified.Contains(query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(70, "qualified symbol contains query");
            if (!String.IsNullOrWhiteSpace(simple) && simple.Contains(query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(60, "simple symbol contains query");
            if (!String.IsNullOrWhiteSpace(symbol.Path) && symbol.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
                return new ScoredSymbolMatch(40, "path contains query");

            return new ScoredSymbolMatch(0, "");
        }

        private static List<CodeGraphNeighborResult> ResolveDirectNeighbors(GraphQueryContext context, CodeGraphSymbolRecord seed, bool includeCallers)
        {
            List<CodeGraphNeighborResult> results = new List<CodeGraphNeighborResult>();
            foreach (CodeGraphEdgeRecord edge in context.Edges)
            {
                if (edge.Kind != CodeGraphEdgeKindEnum.Calls) continue;
                if (includeCallers)
                {
                    if (!SymbolMatchesEndpoint(seed, edge.TargetSymbol)) continue;
                    foreach (CodeGraphSymbolRecord source in ResolveSymbolsForEndpoint(context, edge.SourceSymbol, edge.SourcePath))
                    {
                        results.Add(new CodeGraphNeighborResult
                        {
                            Score = 95,
                            EdgeKind = edge.Kind,
                            TraversalDepth = 1,
                            Symbol = source,
                            Reason = "direct caller"
                        });
                    }
                }
                else
                {
                    if (!SymbolMatchesEndpoint(seed, edge.SourceSymbol)) continue;
                    foreach (CodeGraphSymbolRecord target in ResolveSymbolsForEndpoint(context, edge.TargetSymbol, ""))
                    {
                        results.Add(new CodeGraphNeighborResult
                        {
                            Score = 95,
                            EdgeKind = edge.Kind,
                            TraversalDepth = 1,
                            Symbol = target,
                            Reason = "direct callee"
                        });
                    }
                }
            }

            return results;
        }

        private static List<GraphEdgeHop> ResolveTraversalHops(
            GraphQueryContext context,
            CodeGraphSymbolRecord symbol,
            CodeGraphTraversalDirectionEnum direction)
        {
            List<GraphEdgeHop> hops = new List<GraphEdgeHop>();
            if (direction == CodeGraphTraversalDirectionEnum.Callees || direction == CodeGraphTraversalDirectionEnum.Both)
            {
                foreach (CodeGraphEdgeRecord edge in ResolveEndpointCandidateEdges(context.EdgesBySourceEndpoint, symbol))
                {
                    if (edge.Kind != CodeGraphEdgeKindEnum.Calls) continue;
                    if (!SymbolMatchesEndpoint(symbol, edge.SourceSymbol)) continue;

                    foreach (CodeGraphSymbolRecord target in ResolveSymbolsForEndpoint(context, edge.TargetSymbol, ""))
                    {
                        hops.Add(new GraphEdgeHop(
                            target,
                            "callee traversal",
                            0));
                    }
                }
            }

            if (direction == CodeGraphTraversalDirectionEnum.Callers || direction == CodeGraphTraversalDirectionEnum.Both)
            {
                foreach (CodeGraphEdgeRecord edge in ResolveEndpointCandidateEdges(context.EdgesByTargetEndpoint, symbol))
                {
                    if (edge.Kind != CodeGraphEdgeKindEnum.Calls) continue;
                    if (!SymbolMatchesEndpoint(symbol, edge.TargetSymbol)) continue;

                    foreach (CodeGraphSymbolRecord source in ResolveSymbolsForEndpoint(context, edge.SourceSymbol, edge.SourcePath))
                    {
                        hops.Add(new GraphEdgeHop(
                            source,
                            "caller traversal",
                            0));
                    }
                }
            }

            return hops;
        }

        private static List<CodeGraphEdgeRecord> ResolveEndpointCandidateEdges(
            Dictionary<string, List<CodeGraphEdgeRecord>> lookup,
            CodeGraphSymbolRecord symbol)
        {
            List<CodeGraphEdgeRecord> candidates = new List<CodeGraphEdgeRecord>();
            HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddEndpointCandidateEdges(lookup, NormalizeGraphEndpoint(symbol.QualifiedName), keys, candidates);
            AddEndpointCandidateEdges(lookup, NormalizeGraphEndpoint(symbol.SimpleName), keys, candidates);
            return candidates;
        }

        private static void AddEndpointCandidateEdges(
            Dictionary<string, List<CodeGraphEdgeRecord>> lookup,
            string key,
            HashSet<string> keys,
            List<CodeGraphEdgeRecord> candidates)
        {
            if (String.IsNullOrWhiteSpace(key)) return;
            if (!keys.Add(key)) return;
            if (!lookup.TryGetValue(key, out List<CodeGraphEdgeRecord>? bucket)) return;
            candidates.AddRange(bucket);
        }

        private static bool SymbolMatchesEndpoint(CodeGraphSymbolRecord symbol, string endpoint)
        {
            if (String.IsNullOrWhiteSpace(endpoint)) return false;
            string normalizedEndpoint = NormalizeGraphEndpoint(endpoint);
            if (!String.IsNullOrWhiteSpace(symbol.QualifiedName)
                && (String.Equals(symbol.QualifiedName, normalizedEndpoint, StringComparison.OrdinalIgnoreCase)
                    || symbol.QualifiedName.EndsWith("." + normalizedEndpoint, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (!String.IsNullOrWhiteSpace(symbol.SimpleName)
                && String.Equals(symbol.SimpleName, normalizedEndpoint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static List<CodeGraphSymbolRecord> ResolveSymbolsForEndpoint(GraphQueryContext context, string endpoint, string fallbackPath)
        {
            string normalizedEndpoint = NormalizeGraphEndpoint(endpoint);
            if (!String.IsNullOrWhiteSpace(normalizedEndpoint)
                && context.SymbolLookup.TryGetValue(normalizedEndpoint, out List<CodeGraphSymbolRecord>? matches)
                && matches.Count > 0)
            {
                return matches;
            }

            if (!String.IsNullOrWhiteSpace(normalizedEndpoint))
            {
                string dottedSuffix = "." + normalizedEndpoint;
                List<CodeGraphSymbolRecord> suffixMatches = context.Symbols
                    .Where(s =>
                        (!String.IsNullOrWhiteSpace(s.QualifiedName)
                            && s.QualifiedName.EndsWith(dottedSuffix, StringComparison.OrdinalIgnoreCase))
                        || (!String.IsNullOrWhiteSpace(s.SimpleName)
                            && String.Equals(s.SimpleName, normalizedEndpoint, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(s => !String.IsNullOrWhiteSpace(fallbackPath) && String.Equals(s.Path, fallbackPath, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(s => s.StartLine)
                    .Take(_DefaultGraphNeighborLimit)
                    .ToList();
                if (suffixMatches.Count > 0) return suffixMatches;
            }

            if (!String.IsNullOrWhiteSpace(fallbackPath))
            {
                List<CodeGraphSymbolRecord> pathMatches = context.Symbols
                    .Where(s => String.Equals(s.Path, fallbackPath, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.StartLine)
                    .Take(1)
                    .ToList();
                if (pathMatches.Count > 0) return pathMatches;
            }

            return new List<CodeGraphSymbolRecord>
            {
                new CodeGraphSymbolRecord
                {
                    Path = fallbackPath ?? "",
                    SimpleName = normalizedEndpoint,
                    QualifiedName = normalizedEndpoint,
                    Kind = CodeGraphSymbolKindEnum.Unknown,
                    StartLine = 1,
                    EndLine = 1
                }
            };
        }

        private static string NormalizeGraphEndpoint(string? endpoint)
        {
            string value = (endpoint ?? "").Trim();
            if (String.IsNullOrWhiteSpace(value)) return "";
            int parenIndex = value.IndexOf('(');
            if (parenIndex > 0) value = value.Substring(0, parenIndex).Trim();
            int genericIndex = value.IndexOf('<');
            if (genericIndex > 0) value = value.Substring(0, genericIndex).Trim();
            if (value.Contains('.'))
            {
                string last = value.Substring(value.LastIndexOf('.') + 1).Trim();
                if (!String.IsNullOrWhiteSpace(last)) return last;
            }
            return value;
        }

        private static bool EdgeEndpointsIncluded(GraphQueryContext context, CodeGraphEdgeRecord edge, HashSet<string> includedKeys)
        {
            if (edge == null || includedKeys == null || includedKeys.Count == 0) return false;

            bool sourceIncluded = ResolveSymbolsForEndpoint(context, edge.SourceSymbol, edge.SourcePath)
                .Any(s => includedKeys.Contains(BuildSymbolKey(s)));
            if (!sourceIncluded) return false;

            bool targetIncluded = ResolveSymbolsForEndpoint(context, edge.TargetSymbol, "")
                .Any(s => includedKeys.Contains(BuildSymbolKey(s)));
            return targetIncluded;
        }

        private static string BuildSymbolKey(CodeGraphSymbolRecord symbol)
        {
            if (!String.IsNullOrWhiteSpace(symbol.QualifiedName)) return symbol.QualifiedName.Trim();
            if (!String.IsNullOrWhiteSpace(symbol.SimpleName)) return symbol.SimpleName.Trim();
            if (!String.IsNullOrWhiteSpace(symbol.Path)) return symbol.Path.Trim() + ":" + symbol.StartLine;
            return "";
        }

        private static string SelectSymbolName(CodeGraphSymbolRecord symbol)
        {
            if (!String.IsNullOrWhiteSpace(symbol.QualifiedName)) return symbol.QualifiedName;
            if (!String.IsNullOrWhiteSpace(symbol.SimpleName)) return symbol.SimpleName;
            return "";
        }

        private static ImpactAccumulator GetOrCreateImpactAccumulator(Dictionary<string, ImpactAccumulator> accumulators, CodeGraphSymbolRecord symbol)
        {
            string key = BuildSymbolKey(symbol);
            if (!accumulators.TryGetValue(key, out ImpactAccumulator? accumulator))
            {
                accumulator = new ImpactAccumulator(symbol);
                accumulators[key] = accumulator;
            }
            return accumulator;
        }

        private static int ClampGraphDepth(int requested, int defaultValue)
        {
            int depth = requested > 0 ? requested : defaultValue;
            if (depth < 1) depth = 1;
            if (depth > _MaxGraphDepth) depth = _MaxGraphDepth;
            return depth;
        }

        private static int ClampGraphLimit(int requested, int defaultValue, int maxValue)
        {
            int limit = requested > 0 ? requested : defaultValue;
            if (limit < 1) limit = 1;
            if (limit > maxValue) limit = maxValue;
            return limit;
        }

        private static double ScoreTraversalDepth(int depth)
        {
            return Math.Max(1, 100 - (depth * 12));
        }

        private static void ClassifyTestSignal(CodeGraphSymbolRecord symbol, out bool explicitSignal, out bool conventionSignal, out string reason)
        {
            explicitSignal = false;
            conventionSignal = false;
            reason = "";

            string path = symbol.Path ?? "";
            string simple = symbol.SimpleName ?? "";
            string qualified = symbol.QualifiedName ?? "";

            if (LooksLikeExplicitTestPath(path))
            {
                explicitSignal = true;
                reason = "explicit test file path signal";
                return;
            }

            if (simple.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
                || simple.EndsWith("Test", StringComparison.OrdinalIgnoreCase)
                || qualified.Contains(".Tests.", StringComparison.OrdinalIgnoreCase))
            {
                explicitSignal = true;
                reason = "explicit test symbol naming signal";
                return;
            }

            if (LooksLikeTestPath(path))
            {
                conventionSignal = true;
                reason = "test path naming convention";
            }
        }

        private static bool LooksLikeExplicitTestPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string normalized = path.Replace('\\', '/');
            if (normalized.Contains("/test/", StringComparison.OrdinalIgnoreCase)) return true;
            if (normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase)) return true;
            if (normalized.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool LooksLikeTestPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string normalized = path.Replace('\\', '/');
            if (normalized.EndsWith("Test.cs", StringComparison.OrdinalIgnoreCase)) return true;
            if (normalized.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)) return true;
            if (normalized.EndsWith("Spec.cs", StringComparison.OrdinalIgnoreCase)) return true;
            if (normalized.Contains("/integration/", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static AffectedTestAccumulator GetOrCreateAffectedTestAccumulator(Dictionary<string, AffectedTestAccumulator> accumulators, string path)
        {
            string key = String.IsNullOrWhiteSpace(path) ? "<unknown>" : path;
            if (!accumulators.TryGetValue(key, out AffectedTestAccumulator? accumulator))
            {
                accumulator = new AffectedTestAccumulator(path);
                accumulators[key] = accumulator;
            }
            return accumulator;
        }

        private static void AddReason(List<string> reasons, string reason)
        {
            if (String.IsNullOrWhiteSpace(reason)) return;
            if (reasons.Contains(reason, StringComparer.OrdinalIgnoreCase)) return;
            reasons.Add(reason);
        }

        private async Task<string> ResolveRepositoryPathAsync(Vessel vessel, CancellationToken token)
        {
            string? existing = await TryFindExistingRepositoryPathAsync(vessel, token).ConfigureAwait(false);
            if (existing != null)
            {
                return existing;
            }

            string repoPath = GetDefaultRepositoryPath(vessel);
            if (String.IsNullOrWhiteSpace(vessel.RepoUrl))
            {
                throw new InvalidOperationException("Vessel " + vessel.Id + " has no usable repository path or repo URL.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(repoPath)!);
            await _Git.CloneBareAsync(vessel.RepoUrl!, repoPath, token).ConfigureAwait(false);
            vessel.LocalPath = repoPath;
            await _Database.Vessels.UpdateAsync(vessel, token).ConfigureAwait(false);
            return repoPath;
        }

        /// <summary>
        /// Find the vessel's usable local repository without creating anything: its local path, then its
        /// working directory. Returns null when neither is a repository.
        /// </summary>
        private async Task<string?> TryFindExistingRepositoryPathAsync(Vessel vessel, CancellationToken token)
        {
            string repoPath = GetDefaultRepositoryPath(vessel);
            if (Directory.Exists(repoPath) && await _Git.IsRepositoryAsync(repoPath, token).ConfigureAwait(false))
            {
                return repoPath;
            }

            if (!String.IsNullOrWhiteSpace(vessel.WorkingDirectory) &&
                Directory.Exists(vessel.WorkingDirectory) &&
                await _Git.IsRepositoryAsync(vessel.WorkingDirectory, token).ConfigureAwait(false))
            {
                return vessel.WorkingDirectory;
            }

            return null;
        }

        private string GetDefaultRepositoryPath(Vessel vessel)
        {
            return vessel.LocalPath ?? Path.Combine(_Settings.ReposDirectory, vessel.Name + ".git");
        }

        /// <summary>
        /// Resolve the default-branch commit of the vessel's existing local repository. Reads only: a
        /// missing repository yields null and is never cloned here.
        /// </summary>
        private async Task<string?> TryResolveCurrentCommitAsync(Vessel vessel, CancellationToken token)
        {
            string? repoPath = await TryFindExistingRepositoryPathAsync(vessel, token).ConfigureAwait(false);
            if (repoPath == null) return null;
            return await TryResolveDefaultBranchCommitAsync(repoPath, vessel.DefaultBranch, token).ConfigureAwait(false);
        }

        private async Task<string?> TryResolveDefaultBranchCommitAsync(string repoPath, string defaultBranch, CancellationToken token)
        {
            try
            {
                return await ResolveDefaultBranchCommitAsync(repoPath, defaultBranch, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not resolve " + defaultBranch + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        private async Task<string> ResolveDefaultBranchCommitAsync(string repoPath, string defaultBranch, CancellationToken token)
        {
            List<string> refs = new List<string>
            {
                "refs/remotes/origin/" + defaultBranch,
                "origin/" + defaultBranch,
                "refs/heads/" + defaultBranch,
                defaultBranch,
                "HEAD"
            };

            foreach (string gitRef in refs)
            {
                try
                {
                    string output = await RunGitAsync(repoPath, token, "rev-parse", "--verify", gitRef).ConfigureAwait(false);
                    string sha = output.Trim();
                    if (!String.IsNullOrEmpty(sha)) return sha;
                }
                catch
                {
                }
            }

            throw new InvalidOperationException("Unable to resolve default branch " + defaultBranch + " in " + repoPath);
        }

        private async Task ExtractCommitArchiveAsync(string repoPath, string commitSha, string destinationDirectory, CancellationToken token)
        {
            string archivePath = Path.Combine(Path.GetTempPath(), "armada-code-index-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                await RunGitAsync(repoPath, token, "archive", "--format=zip", "-o", archivePath, commitSha).ConfigureAwait(false);
                ZipFile.ExtractToDirectory(archivePath, destinationDirectory);
            }
            finally
            {
                try
                {
                    if (File.Exists(archivePath)) File.Delete(archivePath);
                }
                catch
                {
                }
            }
        }

        private List<CodeIndexRecord> BuildRecordsFromDirectory(
            Vessel vessel,
            string commitSha,
            string rootDirectory,
            HashSet<string>? includeOnlyPaths = null)
        {
            List<CodeIndexRecord> records = new List<CodeIndexRecord>();
            string[] files = Directory.GetFiles(rootDirectory, "*", SearchOption.AllDirectories);

            foreach (string file in files)
            {
                string relativePath = NormalizeRepoPath(Path.GetRelativePath(rootDirectory, file));
                if (includeOnlyPaths != null && !includeOnlyPaths.Contains(relativePath)) continue;
                if (!ShouldIndexPath(relativePath, file)) continue;

                string content;
                try
                {
                    content = File.ReadAllText(file, Encoding.UTF8);
                }
                catch
                {
                    continue;
                }

                if (content.IndexOf('\0') >= 0) continue;

                string contentHash = ComputeSha256(content);
                string language = DetectLanguage(relativePath);
                bool isReferenceOnly = IsReferenceOnlyPath(relativePath);
                string[] lines = NormalizeLineEndings(content).Split('\n');

                List<CodeChunkRange> ranges = _Settings.CodeIndex.StructuralChunking
                    ? StructuralChunker.Chunk(lines, language, _Settings.CodeIndex.MaxChunkLines, _Settings.CodeIndex.DuplicateMinLines)
                    : StructuralChunker.ChunkByLineWindows(lines, _Settings.CodeIndex.MaxChunkLines);

                // Reused per-file to avoid an intermediate string[] from LINQ Skip/Take +
                // String.Join + a second Trim allocation per chunk.
                StringBuilder chunkBuilder = new StringBuilder();

                foreach (CodeChunkRange range in ranges)
                {
                    int start = range.StartIndex;
                    int endExclusive = range.EndIndexExclusive;

                    chunkBuilder.Clear();
                    for (int i = start; i < endExclusive; i++)
                    {
                        if (i > start) chunkBuilder.Append('\n');
                        chunkBuilder.Append(lines[i]);
                    }

                    // In-place trim via index scan -- avoids the second string allocation
                    // that a trailing .Trim() would produce when whitespace is present.
                    int trimStart = 0;
                    int trimEnd = chunkBuilder.Length;
                    while (trimStart < trimEnd && Char.IsWhiteSpace(chunkBuilder[trimStart])) trimStart++;
                    while (trimEnd > trimStart && Char.IsWhiteSpace(chunkBuilder[trimEnd - 1])) trimEnd--;
                    if (trimStart >= trimEnd) continue;

                    string chunk = chunkBuilder.ToString(trimStart, trimEnd - trimStart);

                    records.Add(new CodeIndexRecord
                    {
                        VesselId = vessel.Id,
                        Path = relativePath,
                        CommitSha = commitSha,
                        ContentHash = contentHash,
                        Language = language,
                        StartLine = start + 1,
                        EndLine = endExclusive,
                        Freshness = "Fresh",
                        IndexedAtUtc = DateTime.UtcNow,
                        IsReferenceOnly = isReferenceOnly,
                        Content = chunk
                    });
                }
            }

            return records;
        }

        /// <summary>
        /// Give every record a vector from the current provider. Reusable vectors fill unchanged
        /// content, and the provider embeds the rest. All vectors in one index must have the same
        /// length: a kept or reused vector whose length differs from the provider's current output is
        /// dropped and embedded again. Returns the vector length of the index, or null when no record
        /// has a vector.
        /// </summary>
        private async Task<int?> PopulateEmbeddingsAsync(
            string vesselId,
            List<CodeIndexRecord> records,
            Dictionary<string, float[]> reusableVectors,
            CancellationToken token)
        {
            if (_EmbeddingClient == null) return null;

            List<CodeIndexRecord> missing = new List<CodeIndexRecord>();
            foreach (CodeIndexRecord record in records)
            {
                if (record.EmbeddingVector != null && record.EmbeddingVector.Length > 0) continue;

                string chunkHash = ComputeSha256(record.Content ?? "");
                if (reusableVectors.TryGetValue(chunkHash, out float[]? vector))
                {
                    record.EmbeddingVector = vector.ToArray();
                    continue;
                }

                missing.Add(record);
            }

            int? providerDimensions = await EmbedRecordsAsync(vesselId, missing, token).ConfigureAwait(false);
            int? expectedDimensions = providerDimensions ?? MostCommonVectorLength(records);
            if (expectedDimensions == null) return null;

            List<CodeIndexRecord> mismatched = records
                .Where(r => r.EmbeddingVector != null && r.EmbeddingVector.Length > 0 && r.EmbeddingVector.Length != expectedDimensions.Value)
                .ToList();
            if (mismatched.Count > 0)
            {
                _Logging.Warn(_Header + mismatched.Count + " chunk vectors for vessel " + vesselId + " do not have length "
                    + expectedDimensions.Value + "; embedding them again");
                foreach (CodeIndexRecord record in mismatched) record.EmbeddingVector = null;
                await EmbedRecordsAsync(vesselId, mismatched, token).ConfigureAwait(false);
                foreach (CodeIndexRecord record in mismatched)
                {
                    if (record.EmbeddingVector != null && record.EmbeddingVector.Length != expectedDimensions.Value)
                        record.EmbeddingVector = null;
                }
            }

            return expectedDimensions;
        }

        /// <summary>
        /// Embed each record through the provider, in batches with a per-record fallback. A record
        /// the provider fails to embed keeps no vector. Returns the length of the first vector the
        /// provider produced, or null when it produced none.
        /// </summary>
        private async Task<int?> EmbedRecordsAsync(string vesselId, List<CodeIndexRecord> missing, CancellationToken token)
        {
            if (_EmbeddingClient == null || missing.Count == 0) return null;

            int? producedLength = null;
            int batchSize = Math.Max(1, _Settings.CodeIndex.EmbeddingBatchSize);
            int embedded = 0;
            for (int start = 0; start < missing.Count; start += batchSize)
            {
                List<CodeIndexRecord> batch = missing.Skip(start).Take(batchSize).ToList();
                List<string> inputs = batch.Select(r => r.Content ?? "").ToList();
                IReadOnlyList<float[]> vectors;
                try
                {
                    vectors = await _EmbeddingClient.EmbedBatchAsync(inputs, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "embedding batch failed: " + ex.Message);
                    vectors = Array.Empty<float[]>();
                }

                if (vectors.Count == batch.Count)
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        float[] vector = vectors[i];
                        if (vector != null && vector.Length > 0)
                        {
                            batch[i].EmbeddingVector = vector;
                            producedLength ??= vector.Length;
                        }
                    }

                    embedded += batch.Count;
                    LogEmbeddingProgress(embedded, missing.Count, vesselId, "Embedded");
                    continue;
                }

                for (int i = 0; i < batch.Count; i++)
                {
                    CodeIndexRecord record = batch[i];
                    try
                    {
                        float[] vector = await _EmbeddingClient.EmbedAsync(record.Content ?? "", token).ConfigureAwait(false);
                        if (vector != null && vector.Length > 0)
                        {
                            record.EmbeddingVector = vector;
                            producedLength ??= vector.Length;
                        }
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "embedding failed for chunk " + record.Path + ": " + ex.Message);
                    }
                    finally
                    {
                        embedded++;
                        LogEmbeddingProgress(embedded, missing.Count, vesselId, "Embedded");
                    }
                }
            }

            return producedLength;
        }

        private static int? MostCommonVectorLength(List<CodeIndexRecord> records)
        {
            List<IGrouping<int, CodeIndexRecord>> groups = records
                .Where(r => r.EmbeddingVector != null && r.EmbeddingVector.Length > 0)
                .GroupBy(r => r.EmbeddingVector!.Length)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key)
                .ToList();
            return groups.Count == 0 ? null : groups[0].Key;
        }

        /// <summary>
        /// Record embedding completeness on a status, separately from lexical freshness.
        /// </summary>
        private void ApplyEmbeddingCompleteness(CodeIndexStatus status, List<CodeIndexRecord> records, int? embeddingDimensions)
        {
            int embedded = records.Count(r => r.EmbeddingVector != null && r.EmbeddingVector.Length > 0);
            status.EmbeddedChunkCount = embedded;
            status.EmbeddingDimensions = embedded > 0 ? embeddingDimensions : null;
            if (!_Settings.CodeIndex.UseSemanticSearch)
            {
                status.EmbeddingState = _EmbeddingStateDisabled;
                status.MissingEmbeddingCount = 0;
                return;
            }

            if (_EmbeddingClient == null)
            {
                status.EmbeddingState = _EmbeddingStateUnavailable;
                status.MissingEmbeddingCount = records.Count - embedded;
                return;
            }

            status.MissingEmbeddingCount = records.Count - embedded;
            status.EmbeddingState = status.MissingEmbeddingCount == 0 ? _EmbeddingStateComplete : _EmbeddingStateIncomplete;
        }

        /// <summary>
        /// True when a persisted index on the current commit must still be updated because the
        /// provider can fill vectors it lacks. A status written before completeness was tracked
        /// counts as unknown and is checked once.
        /// </summary>
        private bool NeedsEmbeddingRetry(CodeIndexStatus previousStatus)
        {
            if (!_Settings.CodeIndex.UseSemanticSearch || _EmbeddingClient == null) return false;
            return !String.Equals(previousStatus.EmbeddingState, _EmbeddingStateComplete, StringComparison.Ordinal);
        }

        private void LogEmbeddingProgress(int done, int total, string vesselId, string label)
        {
            if (total <= 0) return;
            SetActiveUpdateProgress(vesselId, label, done, total);
            int interval = Math.Max(1, _Settings.CodeIndex.EmbeddingProgressLogInterval);
            if (done < total && done % interval != 0) return;
            _Logging.Info(_Header + label + " " + done + "/" + total + " chunks for vessel " + vesselId);
        }

        private static void SetActiveUpdateProgress(string vesselId, string stage, int? done, int? total)
        {
            if (String.IsNullOrWhiteSpace(vesselId)) return;
            if (!_ActiveUpdates.TryGetValue(vesselId, out CodeIndexActiveUpdate? active)) return;

            active.HeartbeatUtc = DateTime.UtcNow;
            active.Stage = stage;
            active.ProgressDone = done;
            active.ProgressTotal = total;
            if (String.Equals(stage, "embedding chunks", StringComparison.OrdinalIgnoreCase) && done.HasValue)
                active.LastEmbeddingBatchUtc = active.HeartbeatUtc;
        }

        private bool CanReusePersistedIndex(
            CodeIndexStatus? previousStatus,
            string commitSha,
            string indexSettingsFingerprint,
            string embeddingSettingsFingerprint)
        {
            if (previousStatus == null) return false;
            if (String.IsNullOrWhiteSpace(previousStatus.IndexedCommitSha)) return false;
            if (!String.Equals(previousStatus.IndexedCommitSha, commitSha, StringComparison.OrdinalIgnoreCase)) return false;
            if (!String.Equals(previousStatus.IndexSettingsFingerprint, indexSettingsFingerprint, StringComparison.Ordinal)) return false;
            if (!String.Equals(previousStatus.EmbeddingSettingsFingerprint, embeddingSettingsFingerprint, StringComparison.Ordinal)) return false;
            return File.Exists(GetChunksPath(previousStatus.VesselId));
        }

        private bool CanReuseFileRecords(
            CodeIndexStatus? previousStatus,
            string indexSettingsFingerprint,
            List<CodeIndexRecord> previousRecords)
        {
            return previousStatus != null
                && !String.IsNullOrWhiteSpace(previousStatus.IndexedCommitSha)
                && previousRecords.Count > 0
                && String.Equals(previousStatus.IndexSettingsFingerprint, indexSettingsFingerprint, StringComparison.Ordinal);
        }

        private bool CanReuseEmbeddings(
            CodeIndexStatus? previousStatus,
            string embeddingSettingsFingerprint,
            List<CodeIndexRecord> previousRecords)
        {
            return previousStatus != null
                && _Settings.CodeIndex.UseSemanticSearch
                && previousRecords.Any(r => r.EmbeddingVector != null && r.EmbeddingVector.Length > 0)
                && String.Equals(previousStatus.EmbeddingSettingsFingerprint, embeddingSettingsFingerprint, StringComparison.Ordinal);
        }

        private static CodeIndexRecord CloneRecordForCommit(CodeIndexRecord source, string commitSha, DateTime indexedAtUtc, bool keepEmbeddingVector)
        {
            return new CodeIndexRecord
            {
                VesselId = source.VesselId,
                Path = source.Path,
                CommitSha = commitSha,
                ContentHash = source.ContentHash,
                Language = source.Language,
                StartLine = source.StartLine,
                EndLine = source.EndLine,
                Freshness = "Fresh",
                IndexedAtUtc = indexedAtUtc,
                IsReferenceOnly = source.IsReferenceOnly,
                Content = source.Content,
                // EmbeddingVector is treated as immutable post-assignment (callers only
                // overwrite the reference, never mutate in place). Share the reference
                // instead of allocating a fresh 1024-float copy per cloned record.
                EmbeddingVector = keepEmbeddingVector ? source.EmbeddingVector : null
            };
        }

        private async Task<HashSet<string>?> TryGetChangedPathsAsync(
            string repoPath,
            string fromCommit,
            string toCommit,
            CancellationToken token)
        {
            try
            {
                // -z keeps every name raw: without it Git C-quotes non-ASCII names and the quoted
                // text would match neither the stored records nor the files on disk.
                string output = await RunGitAsync(repoPath, token, "diff", "--name-status", "-M", "-z", fromCommit, toCommit).ConfigureAwait(false);
                HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (GitNameStatusEntry entry in GitDiffPaths.ParseNameStatusZ(output))
                {
                    if (!String.IsNullOrEmpty(entry.OldPath)) paths.Add(NormalizeRepoPath(entry.OldPath));
                    paths.Add(NormalizeRepoPath(entry.Path));
                }

                return paths;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not compute incremental changed paths: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Path-only indexability: the exclusion and extension rules of <see cref="ShouldIndexPath"/> without
        /// the on-disk size check, for judging a changed path from a git diff where the file is not staged.
        /// </summary>
        private bool IsIndexableSourcePath(string relativePath)
        {
            if (String.IsNullOrWhiteSpace(relativePath)) return false;
            string fileName = Path.GetFileName(relativePath);
            string extension = Path.GetExtension(relativePath);
            string normalized = "/" + relativePath.Replace('\\', '/').Trim('/') + "/";

            if (IsSecretOrCredentialPath(fileName, extension, normalized)) return false;

            if (!IsReferenceOnlyPath(relativePath))
            {
                string[] segments = relativePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string segment in segments)
                {
                    if (ContainsOrdinalIgnoreCase(_Settings.CodeIndex.ExcludedDirectoryNames, segment)) return false;
                }

                foreach (string fragment in _Settings.CodeIndex.ExcludedPathFragments)
                {
                    if (!String.IsNullOrWhiteSpace(fragment) && normalized.Contains(fragment.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }

            if (ContainsOrdinalIgnoreCase(_Settings.CodeIndex.ExcludedFileNames, fileName)) return false;
            if (!String.IsNullOrEmpty(extension) && ContainsOrdinalIgnoreCase(_Settings.CodeIndex.ExcludedExtensions, extension)) return false;
            return IsSourceExtension(extension);
        }

        private bool ShouldIndexPath(string relativePath, string absolutePath)
        {
            string fileName = Path.GetFileName(relativePath);
            string extension = Path.GetExtension(relativePath);
            string normalized = "/" + relativePath.Replace('\\', '/').Trim('/') + "/";

            if (IsSecretOrCredentialPath(fileName, extension, normalized)) return false;

            bool referenceOnly = IsReferenceOnlyPath(relativePath);
            if (!referenceOnly)
            {
                string[] segments = relativePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string segment in segments)
                {
                    if (ContainsOrdinalIgnoreCase(_Settings.CodeIndex.ExcludedDirectoryNames, segment)) return false;
                }

                foreach (string fragment in _Settings.CodeIndex.ExcludedPathFragments)
                {
                    if (!String.IsNullOrWhiteSpace(fragment) && normalized.Contains(fragment.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            if (ContainsOrdinalIgnoreCase(_Settings.CodeIndex.ExcludedFileNames, fileName)) return false;
            if (!String.IsNullOrEmpty(extension) && ContainsOrdinalIgnoreCase(_Settings.CodeIndex.ExcludedExtensions, extension)) return false;

            FileInfo info = new FileInfo(absolutePath);
            return info.Length <= _Settings.CodeIndex.MaxFileBytes;
        }

        private bool IsSecretOrCredentialPath(string fileName, string extension, string normalizedPath)
        {
            if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return true;
            if (fileName.Contains("secret", StringComparison.OrdinalIgnoreCase) && !IsSourceExtension(extension)) return true;
            if (fileName.Contains("password", StringComparison.OrdinalIgnoreCase) && !IsSourceExtension(extension)) return true;
            if (fileName.Contains("token", StringComparison.OrdinalIgnoreCase) && !IsSourceExtension(extension)) return true;
            if (fileName.Contains("credential", StringComparison.OrdinalIgnoreCase) && !IsSourceExtension(extension)) return true;

            string[] blockedFragments =
            {
                "/.secrets/",
                "/secrets/",
                "/secret/",
                "/credentials/",
                "/private-keys/"
            };

            foreach (string fragment in blockedFragments)
            {
                if (normalizedPath.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private bool IsSourceExtension(string extension)
        {
            string ext = extension ?? "";
            return ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".fs", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".vb", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".py", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".java", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".kt", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".rs", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".go", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsReferenceOnlyPath(string relativePath)
        {
            string normalized = "/" + relativePath.Replace('\\', '/').Trim('/') + "/";
            foreach (string fragment in _Settings.CodeIndex.ReferenceOnlyPathFragments)
            {
                if (!String.IsNullOrWhiteSpace(fragment) &&
                    normalized.Contains(fragment.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsOrdinalIgnoreCase(List<string> values, string candidate)
        {
            foreach (string value in values)
            {
                if (String.Equals(value, candidate, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static string NormalizeRepoPath(string path)
        {
            return (path ?? "").Replace('\\', '/').TrimStart('/');
        }

        private static string NormalizeLineEndings(string content)
        {
            return (content ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        }

        private static string ComputeSha256(string content)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(content ?? "");
            byte[] hash = SHA256.HashData(bytes);
            StringBuilder builder = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
            {
                builder.Append(b.ToString("x2"));
            }

            return builder.ToString();
        }

        private static Dictionary<string, float[]> BuildReusableVectors(List<CodeIndexRecord>? previousRecords)
        {
            Dictionary<string, float[]> reusableVectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
            if (previousRecords == null) return reusableVectors;
            foreach (CodeIndexRecord previous in previousRecords)
            {
                if (previous.EmbeddingVector == null || previous.EmbeddingVector.Length == 0) continue;
                string chunkHash = ComputeSha256(previous.Content ?? "");
                if (!reusableVectors.ContainsKey(chunkHash))
                {
                    reusableVectors[chunkHash] = previous.EmbeddingVector;
                }
            }

            return reusableVectors;
        }

        private string BuildIndexSettingsFingerprint()
        {
            object payload = new
            {
                _Settings.CodeIndex.MaxFileBytes,
                _Settings.CodeIndex.MaxChunkLines,
                _Settings.CodeIndex.StructuralChunking,
                _Settings.CodeIndex.DuplicateMinLines,
                ExcludedDirectoryNames = NormalizeList(_Settings.CodeIndex.ExcludedDirectoryNames),
                ExcludedFileNames = NormalizeList(_Settings.CodeIndex.ExcludedFileNames),
                ExcludedExtensions = NormalizeList(_Settings.CodeIndex.ExcludedExtensions),
                ExcludedPathFragments = NormalizeList(_Settings.CodeIndex.ExcludedPathFragments),
                ReferenceOnlyPathFragments = NormalizeList(_Settings.CodeIndex.ReferenceOnlyPathFragments)
            };
            return ComputeSha256(JsonSerializer.Serialize(payload, _JsonOptions));
        }

        private string BuildEmbeddingSettingsFingerprint()
        {
            object payload = new
            {
                _Settings.CodeIndex.UseSemanticSearch,
                Model = _Settings.CodeIndex.UseSemanticSearch ? ResolveEffectiveEmbeddingModel() : "",
                BaseUrl = _Settings.CodeIndex.UseSemanticSearch ? ResolveEffectiveEmbeddingBaseUrl() : ""
            };
            return ComputeSha256(JsonSerializer.Serialize(payload, _JsonOptions));
        }

        /// <summary>
        /// The model the embedding client actually calls: the client's own model (a registered
        /// endpoint can override the settings), else the settings model.
        /// </summary>
        private string ResolveEffectiveEmbeddingModel()
        {
            string? model = _EmbeddingClient?.EffectiveModel;
            return String.IsNullOrWhiteSpace(model) ? _Settings.CodeIndex.EmbeddingModel : model;
        }

        private string ResolveEffectiveEmbeddingBaseUrl()
        {
            string? baseUrl = _EmbeddingClient?.EffectiveBaseUrl;
            return String.IsNullOrWhiteSpace(baseUrl) ? _Settings.CodeIndex.EmbeddingApiBaseUrl : baseUrl;
        }

        private static List<string> NormalizeList(List<string> values)
        {
            return values
                .Where(v => !String.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim().Replace('\\', '/').ToLowerInvariant())
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToList();
        }

        private static int CountDocuments(List<CodeIndexRecord> records)
        {
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeIndexRecord record in records)
            {
                paths.Add(record.Path);
            }

            return paths.Count;
        }

        private string DetectLanguage(string relativePath)
        {
            string extension = Path.GetExtension(relativePath).ToLowerInvariant();
            return extension switch
            {
                ".cs" => "csharp",
                ".fs" => "fsharp",
                ".vb" => "vbnet",
                ".ts" => "typescript",
                ".tsx" => "typescript",
                ".js" => "javascript",
                ".jsx" => "javascript",
                ".json" => "json",
                ".md" => "markdown",
                ".yml" => "yaml",
                ".yaml" => "yaml",
                ".xml" => "xml",
                ".html" => "html",
                ".css" => "css",
                ".ps1" => "powershell",
                ".sh" => "shell",
                ".py" => "python",
                ".java" => "java",
                ".kt" => "kotlin",
                ".rs" => "rust",
                ".go" => "go",
                ".sql" => "sql",
                _ => extension.TrimStart('.')
            };
        }

        internal static string[] SplitQueryTerms(string query)
        {
            // Cap the distinct-term set so lexical scoring cost stays independent of query size. A
            // multi-KB brief used as a search Goal would otherwise yield hundreds of terms, each driving
            // a full-content IndexOf scan across every record. The first _MaxQueryTerms distinct terms
            // preserve the most relevant leading signal (title + opening of the description).
            return (query ?? "")
                .Split(new[] { ' ', '\t', '\r', '\n', '.', ',', ';', ':', '(', ')', '[', ']', '{', '}', '/', '\\', '-', '_' },
                    StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length > 1)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(_MaxQueryTerms)
                .ToArray();
        }

        private int ClampLimit(int requested, int defaultLimit)
        {
            int limit = requested > 0 ? requested : defaultLimit;
            if (limit < 1) limit = 1;
            if (limit > 100) limit = 100;
            return limit;
        }

        private double ScoreRecord(CodeIndexRecord record, string query, string[] terms, float[]? queryVector)
        {
            double lexicalScore = ComputeLexicalScore(record, query, terms);
            bool useSemantic =
                queryVector != null
                && queryVector.Length > 0
                && record.EmbeddingVector != null
                && record.EmbeddingVector.Length > 0
                && record.EmbeddingVector.Length == queryVector.Length;

            if (!useSemantic)
                return lexicalScore;

            double rawCosine = CosineSimilarity(queryVector!, record.EmbeddingVector!);
            double semanticScore = rawCosine;
            if (semanticScore < 0) semanticScore = 0;
            if (semanticScore > 1) semanticScore = 1;

            double lexicalNormalized = lexicalScore / 40.0;
            if (lexicalNormalized < 0) lexicalNormalized = 0;
            if (lexicalNormalized > 1) lexicalNormalized = 1;

            CodeIndexSettings codeIndex = _Settings.CodeIndex;
            return semanticScore * codeIndex.SemanticWeight + lexicalNormalized * codeIndex.LexicalWeight;
        }

        internal static double ComputeLexicalScore(CodeIndexRecord record, string query, string[] terms)
        {
            double score = 0;
            string content = record.Content ?? "";
            string path = record.Path ?? "";

            // The whole-query Contains needle is O(contentLength x queryLength) per record. A short query
            // (a real search phrase or a capped Goal) is cheap; a multi-KB brief is not, and it can never
            // usefully match a full file's content as one contiguous substring anyway. Gate the needle on
            // query length so a large brief degrades to per-term scoring instead of a pathological scan.
            if (!String.IsNullOrWhiteSpace(query) && query.Length <= _MaxQueryContainsLength)
            {
                if (content.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 8;
                if (path.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 12;
            }

            foreach (string term in terms)
            {
                score += CountOccurrences(content, term) * 1.0;
                score += CountOccurrences(path, term) * 4.0;
            }

            return score;
        }

        private static double CosineSimilarity(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length == 0 || b.Length == 0 || a.Length != b.Length)
                return 0.0;

            double dot = 0;
            double magA = 0;
            double magB = 0;
            for (int i = 0; i < a.Length; i++)
            {
                double fa = a[i];
                double fb = b[i];
                dot += fa * fb;
                magA += fa * fa;
                magB += fb * fb;
            }

            if (magA <= 0 || magB <= 0)
                return 0.0;

            return dot / (Math.Sqrt(magA) * Math.Sqrt(magB));
        }

        private static int CountOccurrences(string text, string term)
        {
            if (String.IsNullOrEmpty(text) || String.IsNullOrEmpty(term)) return 0;

            int count = 0;
            int index = 0;
            while (index < text.Length)
            {
                int found = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                count++;
                index = found + term.Length;
            }

            return count;
        }

        private string BuildExcerpt(string content, string[] terms)
        {
            string compact = NormalizeLineEndings(content ?? "").Trim();
            if (compact.Length <= 240) return compact;

            int firstMatch = -1;
            foreach (string term in terms)
            {
                int index = compact.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (index >= 0 && (firstMatch < 0 || index < firstMatch)) firstMatch = index;
            }

            if (firstMatch < 0) firstMatch = 0;
            int start = Math.Max(0, firstMatch - 80);
            int length = Math.Min(240, compact.Length - start);
            string excerpt = compact.Substring(start, length).Trim();
            if (start > 0) excerpt = "..." + excerpt;
            if (start + length < compact.Length) excerpt += "...";
            return excerpt;
        }

        private CodeIndexRecord CopyRecord(CodeIndexRecord record, bool includeEmbeddingVector)
        {
            return new CodeIndexRecord
            {
                VesselId = record.VesselId,
                Path = record.Path,
                CommitSha = record.CommitSha,
                ContentHash = record.ContentHash,
                Language = record.Language,
                StartLine = record.StartLine,
                EndLine = record.EndLine,
                Freshness = record.Freshness,
                IndexedAtUtc = record.IndexedAtUtc,
                IsReferenceOnly = record.IsReferenceOnly,
                Content = record.Content,
                // Retained responses omit vectors unless a caller explicitly requests them
                // for debugging. Never expose the index-owned array: a deliberate copy keeps
                // caller mutation from changing the in-memory search records.
                EmbeddingVector = includeEmbeddingVector && record.EmbeddingVector != null
                    ? (float[])record.EmbeddingVector.Clone()
                    : null
            };
        }

        private async Task<GraphContextPackExpansion> BuildGraphContextPackExpansionAsync(
            string vesselId,
            string goal,
            CodeSearchResponse search,
            CancellationToken token)
        {
            GraphContextPackExpansion expansion = new GraphContextPackExpansion();

            GraphQueryContext context;
            try
            {
                context = await LoadGraphQueryContextAsync(vesselId, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Budget/caller cancellation must surface so BuildContextPackAsync can degrade to the
                // search-only pack rather than being swallowed as a generic graph_expansion_failed.
                throw;
            }
            catch (Exception ex)
            {
                expansion.Warnings.Add("graph_expansion_failed: " + ex.Message);
                return expansion;
            }

            if (context.Symbols.Count == 0 || context.Edges.Count == 0)
            {
                token.ThrowIfCancellationRequested();
                foreach (string warning in context.Warnings)
                {
                    expansion.Warnings.Add("graph_expansion: " + warning);
                }
                return expansion;
            }

            token.ThrowIfCancellationRequested();

            Dictionary<string, CodeGraphSymbolRecord> seedsByKey = new Dictionary<string, CodeGraphSymbolRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeGraphSymbolRecord seed in ResolveSeedSymbols(context, goal, 5))
            {
                string key = BuildSymbolKey(seed);
                if (!String.IsNullOrWhiteSpace(key)) seedsByKey[key] = seed;
            }

            HashSet<string> resultPaths = new HashSet<string>(
                search.Results.Select(r => r.Record?.Path ?? "").Where(p => !String.IsNullOrWhiteSpace(p)),
                StringComparer.OrdinalIgnoreCase);

            foreach (CodeGraphSymbolRecord symbol in context.Symbols
                .Where(s => resultPaths.Contains(s.Path))
                .OrderBy(s => s.StartLine)
                .Take(8))
            {
                string key = BuildSymbolKey(symbol);
                if (!String.IsNullOrWhiteSpace(key)) seedsByKey[key] = symbol;
            }

            if (seedsByKey.Count == 0)
            {
                return expansion;
            }

            Dictionary<string, CodeGraphImpactResult> impactByKey = new Dictionary<string, CodeGraphImpactResult>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeGraphSymbolRecord seed in seedsByKey.Values.Take(8))
            {
                token.ThrowIfCancellationRequested();
                CodeGraphImpactResponse impact = ComputeImpact(
                    context,
                    SelectSymbolName(seed),
                    CodeGraphTraversalDirectionEnum.Both,
                    2,
                    20,
                    token);

                foreach (CodeGraphImpactResult result in impact.Results)
                {
                    string key = BuildSymbolKey(result.Symbol);
                    if (String.IsNullOrWhiteSpace(key)) continue;
                    if (!impactByKey.TryGetValue(key, out CodeGraphImpactResult? existing) || result.Score > existing.Score)
                    {
                        impactByKey[key] = result;
                    }
                }
            }

            List<CodeGraphImpactResult> impacts = impactByKey.Values
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.MinDepth)
                .ThenBy(r => SelectSymbolName(r.Symbol), StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();

            if (impacts.Count == 0)
            {
                return expansion;
            }

            StringBuilder builder = new StringBuilder();
            builder.AppendLine("## Symbol Graph Context");
            builder.AppendLine();
            builder.AppendLine("Graph expansion from indexed supported-language symbol sidecars. Use it to verify callers, callees, and likely tests before editing.");
            builder.AppendLine();
            builder.AppendLine("### Seed symbols");
            foreach (CodeGraphSymbolRecord seed in seedsByKey.Values.Take(8))
            {
                builder.AppendLine("- " + SelectSymbolName(seed) + " (" + seed.Kind + ", `" + seed.Path + ":" + seed.StartLine + "`)");
                expansion.IncludedFiles.Add(seed.Path);
            }

            builder.AppendLine();
            builder.AppendLine("### Nearby graph impact");
            foreach (CodeGraphImpactResult impact in impacts)
            {
                string reasons = impact.Reasons.Count > 0 ? " -- " + String.Join("; ", impact.Reasons) : "";
                builder.AppendLine("- " + SelectSymbolName(impact.Symbol) + " (" + impact.Symbol.Kind + ", depth " + impact.MinDepth + ", `" + impact.Symbol.Path + ":" + impact.Symbol.StartLine + "`)" + reasons);
                expansion.IncludedFiles.Add(impact.Symbol.Path);
            }

            token.ThrowIfCancellationRequested();

            List<CodeGraphAffectedTestCandidate> affectedTests = BuildAffectedTestCandidates(context, goal, 2, 8, token);
            if (affectedTests.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("### Likely affected tests");
                foreach (CodeGraphAffectedTestCandidate test in affectedTests)
                {
                    builder.AppendLine("- `" + test.TestPath + "` (" + (test.IsExplicitSignal ? "explicit" : "convention") + ", depth " + test.EvidenceDepth + ") " + String.Join("; ", test.Reasons));
                    expansion.IncludedFiles.Add(test.TestPath);
                }
            }

            builder.AppendLine();
            builder.AppendLine("### Graph source excerpts");
            foreach (CodeGraphImpactResult impact in impacts.Take(4))
            {
                token.ThrowIfCancellationRequested();
                CodeGraphSourceSection? section = await TryBuildSourceSectionAsync(vesselId, impact.Symbol, 1, token).ConfigureAwait(false);
                if (section == null || String.IsNullOrWhiteSpace(section.Content)) continue;

                builder.AppendLine();
                builder.AppendLine("#### `" + section.Path + ":" + section.StartLine + "-" + section.EndLine + "`");
                builder.AppendLine();
                builder.AppendLine("```" + DetectLanguage(section.Path));
                builder.AppendLine(section.Content.TrimEnd());
                builder.AppendLine("```");
            }

            expansion.Markdown = builder.ToString().TrimEnd() + "\n";
            expansion.IncludedFiles = expansion.IncludedFiles
                .Where(p => !String.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            expansion.Used = true;
            foreach (string warning in context.Warnings)
            {
                expansion.Warnings.Add("graph_expansion: " + warning);
            }
            return expansion;
        }

        private List<CodeGraphAffectedTestCandidate> BuildAffectedTestCandidates(
            GraphQueryContext context,
            string symbol,
            int maxDepth,
            int maxResults,
            CancellationToken token = default)
        {
            CodeGraphImpactResponse impact = ComputeImpact(
                context,
                symbol,
                CodeGraphTraversalDirectionEnum.Both,
                maxDepth,
                _MaxGraphResults,
                token);

            Dictionary<string, AffectedTestAccumulator> candidates = new Dictionary<string, AffectedTestAccumulator>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeGraphImpactResult hit in impact.Results)
            {
                token.ThrowIfCancellationRequested();
                ClassifyTestSignal(hit.Symbol, out bool explicitSignal, out bool conventionSignal, out string signalReason);
                if (!explicitSignal && !conventionSignal) continue;

                AffectedTestAccumulator bucket = GetOrCreateAffectedTestAccumulator(candidates, hit.Symbol.Path);
                bucket.Path = hit.Symbol.Path;
                bucket.Symbol = SelectSymbolName(hit.Symbol);
                bucket.IsExplicitSignal = explicitSignal || bucket.IsExplicitSignal;
                bucket.MinDepth = Math.Min(bucket.MinDepth, hit.MinDepth);
                bucket.Score = Math.Max(bucket.Score, hit.Score + (explicitSignal ? 150 : 40));
                AddReason(bucket.Reasons, signalReason);
                foreach (string reason in hit.Reasons)
                {
                    if (bucket.Reasons.Count >= 4) break;
                    AddReason(bucket.Reasons, reason);
                }
            }

            return candidates.Values
                .OrderByDescending(c => c.IsExplicitSignal)
                .ThenByDescending(c => c.Score)
                .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .Select(c => new CodeGraphAffectedTestCandidate
                {
                    TestPath = c.Path,
                    Symbol = c.Symbol,
                    Score = c.Score,
                    IsExplicitSignal = c.IsExplicitSignal,
                    EvidenceDepth = c.MinDepth == Int32.MaxValue ? 0 : c.MinDepth,
                    Reasons = c.Reasons.ToList()
                })
                .ToList();
        }

        private async Task<Dictionary<string, double>> BuildGraphSearchBoostsAsync(string vesselId, string query, CancellationToken token)
        {
            Dictionary<string, double> boosts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            GraphQueryContext context;
            try
            {
                context = await LoadGraphQueryContextAsync(vesselId, token).ConfigureAwait(false);
            }
            catch
            {
                return boosts;
            }

            if (context.Symbols.Count == 0) return boosts;

            List<CodeGraphSymbolRecord> seeds = ResolveSeedSymbols(context, query, 8);
            CodeIndexSettings settings = _Settings.CodeIndex;
            foreach (CodeGraphSymbolRecord seed in seeds)
            {
                AddGraphPathBoost(boosts, seed.Path, settings.GraphSeedBoost);

                foreach (CodeGraphNeighborResult caller in ResolveDirectNeighbors(context, seed, includeCallers: true).Take(8))
                {
                    AddGraphPathBoost(boosts, caller.Symbol.Path, settings.GraphNeighborBoost);
                }

                foreach (CodeGraphNeighborResult callee in ResolveDirectNeighbors(context, seed, includeCallers: false).Take(8))
                {
                    AddGraphPathBoost(boosts, callee.Symbol.Path, settings.GraphNeighborBoost);
                }

                if (seed.Kind == CodeGraphSymbolKindEnum.Endpoint || HasTag(seed, "endpoint") || HasTag(seed, "route"))
                {
                    AddGraphPathBoost(boosts, seed.Path, settings.GraphEndpointBoost);
                }
            }

            foreach (CodeGraphSymbolRecord symbol in context.Symbols)
            {
                if (!String.IsNullOrWhiteSpace(symbol.Framework)
                    && query.Contains(symbol.Framework, StringComparison.OrdinalIgnoreCase))
                {
                    AddGraphPathBoost(boosts, symbol.Path, settings.GraphFrameworkBoost);
                }

                foreach (string tag in symbol.Tags)
                {
                    if (!String.IsNullOrWhiteSpace(tag)
                        && query.Contains(tag, StringComparison.OrdinalIgnoreCase))
                    {
                        AddGraphPathBoost(boosts, symbol.Path, settings.GraphTagBoost);
                    }
                }
            }

            return boosts;
        }

        private static void AddGraphPathBoost(Dictionary<string, double> boosts, string path, double score)
        {
            if (String.IsNullOrWhiteSpace(path) || score <= 0) return;
            if (!boosts.TryGetValue(path, out double existing) || score > existing)
            {
                boosts[path] = score;
            }
        }

        private static bool HasTag(CodeGraphSymbolRecord symbol, string tag)
        {
            if (symbol == null || symbol.Tags == null || String.IsNullOrWhiteSpace(tag)) return false;
            return symbol.Tags.Any(t => String.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
        }

        private async Task<CodeGraphSourceSection?> TryBuildSourceSectionAsync(
            string vesselId,
            CodeGraphSymbolRecord symbol,
            int padding,
            CancellationToken token)
        {
            if (symbol == null || String.IsNullOrWhiteSpace(symbol.Path)) return null;

            CodeIndexStatus status = await LoadReadOnlyStatusAsync(vesselId, token).ConfigureAwait(false);
            List<CodeIndexRecord> records = await ReadRecordsAsync(vesselId, status.Freshness, token).ConfigureAwait(false);
            CodeIndexRecord? record = records
                .Where(r => String.Equals(r.Path, symbol.Path, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.StartLine)
                .FirstOrDefault(r => r.StartLine <= symbol.StartLine && r.EndLine >= symbol.StartLine)
                ?? records
                    .Where(r => String.Equals(r.Path, symbol.Path, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(r => Math.Abs(r.StartLine - symbol.StartLine))
                    .FirstOrDefault();

            if (record == null || String.IsNullOrEmpty(record.Content)) return null;

            int start = Math.Max(record.StartLine, symbol.StartLine - Math.Max(0, padding));
            int end = Math.Max(start, Math.Min(record.EndLine, symbol.EndLine + Math.Max(0, padding)));
            string[] lines = record.Content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int localStart = Math.Max(0, start - record.StartLine);
            int localEnd = Math.Min(lines.Length - 1, end - record.StartLine);
            if (localStart >= lines.Length || localEnd < localStart) return null;

            string content = String.Join("\n", lines.Skip(localStart).Take(localEnd - localStart + 1));
            return new CodeGraphSourceSection
            {
                Path = symbol.Path,
                StartLine = start,
                EndLine = start + (localEnd - localStart),
                Content = content
            };
        }

        /// <summary>
        /// Build the header every single-vessel context pack starts with: the goal it was built for, the
        /// indexed commit, the start commit of the mission checkout and whether the two differ, the roots it
        /// covers, the files the mission names, and the sibling inputs a single-vessel index does not hold.
        /// </summary>
        private static string BuildContextPackHeader(
            string goal,
            CodeIndexStatus status,
            bool lexicalOnly,
            ContextPackStartRefState startState,
            List<string> assignedPaths,
            ContextPackSiblingSection siblingSection,
            ContextPackAssignedSection assignedSection)
        {
            string vesselLabel = String.IsNullOrWhiteSpace(status.VesselName) ? status.VesselId : status.VesselName;
            StringBuilder builder = new StringBuilder();
            builder.AppendLine("# Armada Code Context Pack");
            builder.AppendLine();
            builder.AppendLine("Goal: " + goal);
            builder.AppendLine();
            builder.AppendLine("This is repo discovery evidence from Armada's code index. Playbooks, vessel CLAUDE.md, and project CLAUDE.md rules win on conflict.");
            builder.AppendLine();
            builder.AppendLine("VesselId: " + status.VesselId);
            builder.AppendLine("Indexed commit (related evidence and assigned files taken from the index): " + (status.IndexedCommitSha ?? ""));
            builder.AppendLine("Freshness: " + status.Freshness);
            builder.AppendLine("IndexedAtUtc: " + (status.IndexedAtUtc.HasValue ? status.IndexedAtUtc.Value.ToString("o") : ""));
            builder.AppendLine("Start commit (the mission checkout; assigned files marked as read at the start commit): "
                + (String.IsNullOrWhiteSpace(startState.StartCommit) ? "unknown" : startState.StartCommit));
            builder.AppendLine("Start ref: " + DescribeStartRef(startState));
            builder.AppendLine("Commit check: " + DescribeCommitCheck(startState, assignedSection));
            builder.AppendLine("Covered roots: the " + vesselLabel + " repository at the indexed commit"
                + (assignedSection.ReadAtStartCount > 0 ? ", plus the assigned files marked as read at the start commit" : "")
                + (siblingSection.IncludedPaths.Count > 0 ? ", plus the cited sibling files under Sibling files, read in their sibling checkouts" : "")
                + ". Other sibling content, mounted evidence trees and changes after the indexed commit are not in this pack; read or search them directly.");
            builder.AppendLine(assignedPaths.Count == 0
                ? "Assigned files: none named by the mission."
                : "Assigned files: " + String.Join(", ", assignedPaths) + " (" + assignedSection.MatchedPaths.Count + " found, " + assignedSection.MissingPaths.Count + " not found).");
            if (siblingSection.IncludedPaths.Count > 0)
                builder.AppendLine("Sibling inputs in this pack: " + String.Join(", ", siblingSection.IncludedPaths) + ".");
            if (siblingSection.MissingPaths.Count > 0)
            {
                builder.AppendLine("Sibling inputs not in this pack (read them in the sibling checkout): " + String.Join(", ", siblingSection.MissingPaths) + ".");
                builder.AppendLine("Why not in this pack: " + String.Join("; ", siblingSection.MissingReasons) + ".");
            }
            List<string> truncated = assignedSection.TruncatedPaths.Concat(siblingSection.TruncatedPaths).ToList();
            if (truncated.Count > 0)
                builder.AppendLine("Truncated for budget (read them in full in the checkout): " + String.Join(", ", truncated) + ".");
            if (lexicalOnly)
                builder.AppendLine("Search: lexical only. The full pack for this goal could not be built, so this pack ranks chunks by the goal's words alone.");
            return builder.ToString();
        }

        private static string DescribeStartRef(ContextPackStartRefState startState)
        {
            string name = startState.Ref ?? "the default branch";
            if (!String.IsNullOrWhiteSpace(startState.StartCommit)) return name + " (" + startState.StartCommit + ")";
            return name + " (not resolved in the vessel repository)";
        }

        private static string DescribeCommitCheck(ContextPackStartRefState startState, ContextPackAssignedSection assignedSection)
        {
            if (String.IsNullOrWhiteSpace(startState.StartCommit))
                return "the start commit is unknown, so this pack cannot be compared with the mission checkout; verify every snippet against the checkout.";
            if (String.IsNullOrWhiteSpace(startState.IndexedCommit))
                return "the indexed commit is unknown; verify every snippet against the checkout.";
            if (String.Equals(startState.IndexedCommit, startState.StartCommit, StringComparison.OrdinalIgnoreCase))
                return "the indexed commit is the start commit.";

            string changed = startState.ChangedPaths == null
                ? "the files changed between them could not be listed"
                : startState.ChangedPaths.Count + " file(s) changed between them";
            return "the indexed commit " + startState.IndexedCommit + " differs from the start commit " + startState.StartCommit
                + "; " + changed + ". " + assignedSection.ReadAtStartCount
                + " assigned file(s) are read at the start commit; other evidence comes from the indexed commit and may be out of date.";
        }

        private static List<string> MergeManifest(List<string>? declared, List<string> extracted, int limit)
        {
            List<string> merged = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in (declared ?? new List<string>()).Concat(extracted))
            {
                if (String.IsNullOrWhiteSpace(entry)) continue;
                string normalized = entry.Trim().Replace('\\', '/');
                if (!seen.Add(normalized)) continue;
                merged.Add(normalized);
                if (merged.Count >= limit) break;
            }

            return merged;
        }

        /// <summary>
        /// Resolve the commit the mission checkout starts from and, when it is not the indexed commit, the
        /// paths that changed between the two. Reads the existing local repository only; it never clones,
        /// fetches or indexes. A ref that does not resolve leaves the start commit unknown.
        /// </summary>
        private async Task<ContextPackStartRefState> ResolveStartRefStateAsync(string vesselId, string? startRef, CodeIndexStatus status, CancellationToken token)
        {
            ContextPackStartRefState state = new ContextPackStartRefState
            {
                Ref = String.IsNullOrWhiteSpace(startRef) ? null : startRef.Trim(),
                IndexedCommit = status.IndexedCommitSha
            };

            try
            {
                Vessel vessel = await ReadVesselOrThrowAsync(vesselId, token).ConfigureAwait(false);
                state.RepoPath = await TryFindExistingRepositoryPathAsync(vessel, token).ConfigureAwait(false);

                if (state.Ref == null)
                    state.StartCommit = String.IsNullOrWhiteSpace(status.CurrentCommitSha) ? null : status.CurrentCommitSha;
                else if (state.RepoPath != null)
                    state.StartCommit = await TryResolveCommitAsync(state.RepoPath, state.Ref, token).ConfigureAwait(false);

                if (state.RepoPath != null
                    && !String.IsNullOrWhiteSpace(state.StartCommit)
                    && !String.IsNullOrWhiteSpace(state.IndexedCommit)
                    && !String.Equals(state.StartCommit, state.IndexedCommit, StringComparison.OrdinalIgnoreCase))
                {
                    state.ChangedPaths = await TryGetChangedPathsAsync(state.RepoPath, state.IndexedCommit!, state.StartCommit!, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "context pack could not resolve the start ref for vessel " + vesselId + ": " + ex.Message);
            }

            return state;
        }

        private async Task<string?> TryResolveCommitAsync(string repoPath, string gitRef, CancellationToken token)
        {
            // A ref is passed to git as an argument, so a value that reads as an option is refused.
            if (String.IsNullOrWhiteSpace(gitRef) || gitRef.StartsWith("-", StringComparison.Ordinal)) return null;

            string[] candidates = new string[] { gitRef, "refs/remotes/origin/" + gitRef };
            foreach (string candidate in candidates)
            {
                try
                {
                    string output = await RunGitAsync(repoPath, token, "rev-parse", "--verify", "--quiet", candidate + "^{commit}").ConfigureAwait(false);
                    string sha = output.Trim();
                    if (!String.IsNullOrEmpty(sha)) return sha;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Debug(_Header + "start ref candidate " + candidate + " did not resolve in " + repoPath + ": " + ex.Message);
                }
            }

            return null;
        }

        /// <summary>
        /// Read the sibling-checkout files the mission cites into the pack. A cited path such as
        /// <c>../Sibling/src/File.cs</c> is matched to the vessel's declared sibling whose relative path leads it,
        /// and the file is read at that sibling repository's HEAD on this host: only the cited line windows when
        /// the mission cites line ranges, otherwise the file up to the entry budget. Local read only; nothing is
        /// fetched, cloned, embedded or sent anywhere, and secret-shaped paths are never read. Every cited path
        /// that is not read is named with its reason, and every cut is stated.
        /// </summary>
        private async Task<ContextPackSiblingSection> BuildSiblingSectionAsync(
            string vesselId,
            string goal,
            List<string> siblingPaths,
            int charBudget,
            CancellationToken token)
        {
            ContextPackSiblingSection section = new ContextPackSiblingSection();
            if (siblingPaths.Count == 0) return section;

            Vessel? vessel = null;
            try
            {
                vessel = await _Database.Vessels.ReadAsync(vesselId, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "context pack could not read vessel " + vesselId + " for its sibling files: " + ex.Message);
            }

            List<SiblingRepo> siblings = (vessel?.GetSiblingRepos() ?? new List<SiblingRepo>())
                .Where(item => item != null && !String.IsNullOrWhiteSpace(item.VesselRef) && NormalizeSiblingRoot(item.RelativePath).Length > 0)
                .ToList();
            List<CitedLineRange> ranges = CitedLineRangeChecker.Parse(goal);
            int perEntryBudget = Math.Max(800, charBudget / siblingPaths.Count);

            StringBuilder builder = new StringBuilder();
            foreach (string cited in siblingPaths)
            {
                string normalized = cited.Replace('\\', '/').Trim();
                SiblingRepo? sibling = siblings
                    .Where(item => normalized.StartsWith(NormalizeSiblingRoot(item.RelativePath) + "/", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(item => NormalizeSiblingRoot(item.RelativePath).Length)
                    .FirstOrDefault();
                if (sibling == null)
                {
                    section.MarkMissing(cited, "no declared sibling checkout leads this path");
                    continue;
                }

                string root = NormalizeSiblingRoot(sibling.RelativePath);
                string relative = normalized.Substring(root.Length + 1);
                if (relative.Length == 0
                    || relative.StartsWith("-", StringComparison.Ordinal)
                    || relative.StartsWith("/", StringComparison.Ordinal)
                    || relative.Split('/').Any(segment => segment == ".." || segment == "."))
                {
                    section.MarkMissing(cited, "the path climbs out of the sibling checkout");
                    continue;
                }

                string fileName = Path.GetFileName(relative);
                if (IsSecretOrCredentialPath(fileName, Path.GetExtension(relative), "/" + relative.Trim('/') + "/"))
                {
                    section.MarkMissing(cited, "secret-shaped paths are never read into a pack");
                    continue;
                }

                Vessel? siblingVessel = await TryReadSiblingVesselAsync(sibling.VesselRef!, token).ConfigureAwait(false);
                if (siblingVessel == null
                    || (vessel != null && !String.IsNullOrEmpty(vessel.TenantId) && !String.IsNullOrEmpty(siblingVessel.TenantId)
                        && !String.Equals(vessel.TenantId, siblingVessel.TenantId, StringComparison.Ordinal)))
                {
                    section.MarkMissing(cited, "the sibling vessel " + sibling.VesselRef + " is not registered");
                    continue;
                }

                string? repoPath = await TryFindExistingRepositoryPathAsync(siblingVessel, token).ConfigureAwait(false);
                string? commit = repoPath == null ? null : await TryResolveCommitAsync(repoPath, "HEAD", token).ConfigureAwait(false);
                if (repoPath == null || commit == null)
                {
                    section.MarkMissing(cited, "the sibling checkout is not on this host");
                    continue;
                }

                string content;
                try
                {
                    content = await RunGitAsync(repoPath, token, "show", commit + ":" + relative).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Debug(_Header + "could not read sibling file " + relative + " at " + commit + ": " + ex.Message);
                    section.MarkMissing(cited, "the file is not tracked at the sibling's HEAD " + commit);
                    continue;
                }

                List<CitedLineRange> windows = ranges
                    .Where(range => String.Equals(range.Path.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(range => range.StartLine)
                    .ToList();
                if (AppendSiblingFile(builder, cited, root, commit, NormalizeLineEndings(content), windows, perEntryBudget))
                {
                    section.TruncatedPaths.Add(cited);
                    section.Warnings.Add("context_pack_sibling_truncated: " + cited + " is cut for budget; the pack says so and the captain reads the rest");
                }
                section.IncludedPaths.Add(cited);
            }

            if (section.IncludedPaths.Count > 0)
            {
                section.Markdown = "## Sibling files\n\nCited files from the vessel's declared sibling checkouts, read at each sibling's HEAD commit.\n"
                    + builder.ToString();
            }
            return section;
        }

        private async Task<Vessel?> TryReadSiblingVesselAsync(string vesselRef, CancellationToken token)
        {
            try
            {
                Vessel? byId = await _Database.Vessels.ReadAsync(vesselRef, token).ConfigureAwait(false);
                if (byId != null) return byId;
                return await _Database.Vessels.ReadByNameAsync(vesselRef, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "context pack could not read sibling vessel " + vesselRef + ": " + ex.Message);
                return null;
            }
        }

        private static string NormalizeSiblingRoot(string? relativePath)
        {
            string root = (relativePath ?? "").Replace('\\', '/').Trim().TrimEnd('/');
            while (root.StartsWith("./", StringComparison.Ordinal)) root = root.Substring(2);
            return root;
        }

        // Returns true when the sibling file was cut for budget. Cited line ranges are shown as numbered windows
        // with a few lines of context; a file cited without lines is shown from the top.
        private static bool AppendSiblingFile(
            StringBuilder builder,
            string cited,
            string root,
            string commit,
            string content,
            List<CitedLineRange> windows,
            int budget)
        {
            string[] lines = content.TrimEnd('\n').Split('\n');
            string language = Path.GetExtension(cited).TrimStart('.');
            builder.AppendLine();
            builder.AppendLine("### " + cited + " (sibling " + root + ")");
            builder.AppendLine();
            builder.AppendLine("- Commit: " + commit);

            bool truncated = false;
            int used = 0;
            if (windows.Count == 0)
            {
                string body = String.Join("\n", lines);
                if (body.Length > budget)
                {
                    body = body.Substring(0, budget).TrimEnd() + "\n...";
                    truncated = true;
                }
                builder.AppendLine();
                builder.AppendLine("```" + language);
                builder.AppendLine(body);
                builder.AppendLine("```");
            }
            else
            {
                foreach (CitedLineRange window in windows)
                {
                    int start = Math.Max(1, window.StartLine - _SiblingWindowPadding);
                    int end = Math.Min(lines.Length, window.EndLine + _SiblingWindowPadding);
                    if (start > lines.Length)
                    {
                        builder.AppendLine();
                        builder.AppendLine("Lines " + window.StartLine + "-" + window.EndLine + " are past the end of the file (" + lines.Length + " lines).");
                        continue;
                    }

                    StringBuilder numbered = new StringBuilder();
                    for (int line = start; line <= end; line++) numbered.AppendLine(line + ": " + lines[line - 1]);
                    string body = numbered.ToString().TrimEnd();
                    if (used > 0 && used + body.Length > budget)
                    {
                        builder.AppendLine();
                        builder.AppendLine("Further cited windows of " + cited + " are omitted for budget; read them in the sibling checkout.");
                        return true;
                    }
                    if (body.Length > budget)
                    {
                        body = body.Substring(0, budget).TrimEnd() + "\n...";
                        truncated = true;
                    }

                    builder.AppendLine();
                    builder.AppendLine("Lines " + start + "-" + end + " (cited " + window.StartLine + "-" + window.EndLine + "):");
                    builder.AppendLine();
                    builder.AppendLine("```" + language);
                    builder.AppendLine(body);
                    builder.AppendLine("```");
                    used += body.Length;
                }
            }

            if (truncated)
            {
                builder.AppendLine();
                builder.AppendLine("The body of " + cited + " is cut for budget; read the rest in the sibling checkout.");
            }
            return truncated;
        }

        /// <summary>
        /// Read one file at the mission's start commit from the local repository. Local read only: nothing
        /// is embedded, summarized or sent anywhere. Secret-shaped paths are never read.
        /// </summary>
        private async Task<string?> TryReadAtStartCommitAsync(ContextPackStartRefState startState, string path, CancellationToken token)
        {
            if (startState.RepoPath == null || String.IsNullOrWhiteSpace(startState.StartCommit)) return null;
            string normalized = NormalizeRepoPath(path);
            if (String.IsNullOrWhiteSpace(normalized)
                || normalized.IndexOf("..", StringComparison.Ordinal) >= 0
                || normalized.StartsWith("-", StringComparison.Ordinal))
                return null;

            string fileName = Path.GetFileName(normalized);
            string extension = Path.GetExtension(normalized);
            if (IsSecretOrCredentialPath(fileName, extension, "/" + normalized.Trim('/') + "/")) return null;

            try
            {
                return await RunGitAsync(startState.RepoPath, token, "show", startState.StartCommit + ":" + normalized).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not read " + normalized + " at " + startState.StartCommit + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Build the assigned-files section: every file the mission names, before any ranked evidence. An
        /// indexed file contributes its chunks; a file changed after the indexed commit, or absent from the
        /// index, is read at the start commit when the start commit is known; a file found nowhere is listed
        /// as not found so the captain reads it directly.
        /// </summary>
        private async Task<ContextPackAssignedSection> BuildAssignedSectionAsync(
            string vesselId,
            CodeIndexStatus status,
            List<string> assignedPaths,
            ContextPackStartRefState startState,
            int tokenBudget,
            bool reportOnly,
            CancellationToken token)
        {
            ContextPackAssignedSection section = new ContextPackAssignedSection();
            if (assignedPaths.Count == 0) return section;

            List<CodeIndexRecord> records = await ReadRecordsAsync(vesselId, status.Freshness, token).ConfigureAwait(false);
            int charBudget = Math.Max(2000, tokenBudget * 4);
            int assignedShare = reportOnly ? charBudget : charBudget * 3 / 4;
            int perEntryBudget = Math.Max(1200, assignedShare / assignedPaths.Count);

            StringBuilder builder = new StringBuilder();
            builder.AppendLine("## Assigned files");
            builder.AppendLine();
            builder.AppendLine("Files this mission names, before any ranked search evidence.");

            foreach (string entry in assignedPaths)
            {
                List<string> matchedPaths = records
                    .Where(r => ContextPackManifest.Matches(r.Path, entry))
                    .Select(r => r.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .Take(3)
                    .ToList();

                if (matchedPaths.Count == 0)
                {
                    string? fromStart = entry.IndexOf('/') >= 0
                        ? await TryReadAtStartCommitAsync(startState, entry, token).ConfigureAwait(false)
                        : null;
                    if (fromStart != null)
                    {
                        if (AppendFileReadAtStart(builder, entry, startState, fromStart, perEntryBudget)) section.MarkTruncated(entry);
                        section.MatchedPaths.Add(entry);
                        section.ReadAtStartCount++;
                    }
                    else
                    {
                        builder.AppendLine();
                        builder.AppendLine("### " + entry);
                        builder.AppendLine();
                        builder.AppendLine("Not found in the index or at the start commit; read or search for it in the checkout.");
                        section.MissingPaths.Add(entry);
                    }
                    continue;
                }

                foreach (string path in matchedPaths)
                {
                    section.MatchedPaths.Add(path);
                    if (startState.ChangedPaths != null && startState.ChangedPaths.Contains(path))
                    {
                        string? fromStart = await TryReadAtStartCommitAsync(startState, path, token).ConfigureAwait(false);
                        if (fromStart != null)
                        {
                            if (AppendFileReadAtStart(builder, path, startState, fromStart, perEntryBudget)) section.MarkTruncated(path);
                            section.ReadAtStartCount++;
                        }
                        else
                        {
                            builder.AppendLine();
                            builder.AppendLine("### " + path);
                            builder.AppendLine();
                            builder.AppendLine("Changed after the indexed commit and absent at the start commit (deleted or moved); search the checkout.");
                            section.Warnings.Add("assigned_file_absent_at_start: " + path);
                        }
                        continue;
                    }

                    if (AppendIndexedChunks(builder, records.Where(r => String.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)), perEntryBudget))
                        section.MarkTruncated(path);
                }
            }

            section.Markdown = builder.ToString();
            return section;
        }

        // Returns true when the file's chunks were cut for budget. A chunk of an assigned file is shown up to the
        // entry budget, never cut at the ranked-evidence chunk limit, and every cut is stated in the pack.
        private static bool AppendIndexedChunks(StringBuilder builder, IEnumerable<CodeIndexRecord> chunks, int budget)
        {
            int used = 0;
            bool truncated = false;
            foreach (CodeIndexRecord record in chunks.OrderBy(r => r.StartLine))
            {
                int remaining = Math.Max(_RankedChunkContentLimit, budget - used);
                string section = FormatChunk(record, null, remaining);
                if (used > 0 && used + section.Length > budget)
                {
                    builder.AppendLine();
                    builder.AppendLine("Further chunks of " + record.Path + " are omitted for budget; read the file.");
                    return true;
                }

                if ((record.Content ?? "").Trim().Length > remaining) truncated = true;
                builder.Append(section);
                used += section.Length;
            }
            return truncated;
        }

        // Returns true when the file body was cut for budget; the cut is stated beside the body.
        private static bool AppendFileReadAtStart(StringBuilder builder, string path, ContextPackStartRefState startState, string content, int budget)
        {
            string body = NormalizeLineEndings(content).TrimEnd();
            bool truncated = body.Length > budget;
            if (truncated) body = body.Substring(0, budget).TrimEnd() + "\n...";
            string language = Path.GetExtension(path).TrimStart('.');

            builder.AppendLine();
            builder.AppendLine("### " + path + " (read at the start commit)");
            builder.AppendLine();
            builder.AppendLine("- Commit: " + startState.StartCommit);
            builder.AppendLine();
            builder.AppendLine("```" + language);
            builder.AppendLine(body);
            builder.AppendLine("```");
            if (truncated)
            {
                builder.AppendLine();
                builder.AppendLine("The body of " + path + " is cut for budget; read the rest in the checkout.");
            }
            return truncated;
        }

        private static string FormatChunk(CodeIndexRecord record, double? score, int contentLimit = _RankedChunkContentLimit)
        {
            string content = (record.Content ?? "").Trim();
            if (content.Length > contentLimit)
            {
                content = content.Substring(0, contentLimit).TrimEnd() + "\n...";
            }

            StringBuilder section = new StringBuilder();
            section.AppendLine();
            section.AppendLine("### " + record.Path + ":" + record.StartLine + "-" + record.EndLine);
            section.AppendLine();
            section.AppendLine("- Language: " + record.Language);
            if (score.HasValue) section.AppendLine("- Score: " + score.Value.ToString("0.##"));
            section.AppendLine("- Commit: " + record.CommitSha);
            section.AppendLine("- ContentHash: " + record.ContentHash);
            section.AppendLine("- Freshness: " + record.Freshness);
            section.AppendLine();
            section.AppendLine("```" + record.Language);
            section.AppendLine(content);
            section.AppendLine("```");
            return section.ToString();
        }

        /// <summary>
        /// Keep the ranked results that add something beyond the assigned files. A result from an assigned
        /// file is already shown. When the mission names identifiers or files, a result must touch one of
        /// them (in its path or its content); a goal that names neither keeps every ranked result.
        /// </summary>
        private static List<CodeSearchResult> SelectRelatedResults(
            List<CodeSearchResult> results,
            List<string> matchedAssignedPaths,
            List<string> assignedPaths,
            string goal)
        {
            HashSet<string> assigned = new HashSet<string>(matchedAssignedPaths, StringComparer.OrdinalIgnoreCase);
            List<string> subjects = new List<string>(MissionSubjectExtractor.ExtractTerms(goal));
            foreach (string entry in assignedPaths)
            {
                string stem = Path.GetFileNameWithoutExtension(entry);
                if (stem.Length >= MissionSubjectExtractor.MinTermLength && !subjects.Contains(stem, StringComparer.Ordinal))
                    subjects.Add(stem);
            }

            List<CodeSearchResult> related = new List<CodeSearchResult>();
            foreach (CodeSearchResult result in results)
            {
                CodeIndexRecord? record = result.Record;
                if (record == null) continue;
                if (assigned.Contains(record.Path)) continue;
                if (subjects.Count > 0 && !TouchesSubject(record, subjects)) continue;
                related.Add(result);
            }

            return related;
        }

        private static bool TouchesSubject(CodeIndexRecord record, List<string> subjects)
        {
            string path = record.Path ?? "";
            string content = record.Content ?? "";
            foreach (string subject in subjects)
            {
                if (path.Contains(subject, StringComparison.OrdinalIgnoreCase)) return true;
                if (content.Contains(subject, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        private string BuildContextPackMarkdown(
            string header,
            int tokenBudget,
            ContextPackAssignedSection assignedSection,
            ContextPackSiblingSection siblingSection,
            List<CodeSearchResult> relatedResults,
            CodeIndexStatus status,
            ContextPackStartRefState startState)
        {
            int charBudget = Math.Max(2000, tokenBudget * 4);
            bool hasAssigned = !String.IsNullOrEmpty(assignedSection.Markdown);
            StringBuilder builder = new StringBuilder();
            builder.Append(header);
            builder.AppendLine();

            if (hasAssigned)
            {
                builder.Append(assignedSection.Markdown.TrimEnd());
                builder.AppendLine();
                builder.AppendLine();
            }

            if (!String.IsNullOrEmpty(siblingSection.Markdown))
            {
                builder.Append(siblingSection.Markdown.TrimEnd());
                builder.AppendLine();
                builder.AppendLine();
                hasAssigned = true;
            }

            if (relatedResults.Count == 0)
            {
                // One line instead of unrelated ranked prose: nothing in the index touches what the mission names.
                if (assignedSection.MatchedPaths.Count == 0)
                    builder.AppendLine(NoRelevantChunkLine(status));
                return builder.ToString().TrimEnd() + "\n";
            }

            builder.AppendLine(hasAssigned ? "## Related evidence" : "## Evidence");
            builder.AppendLine();
            builder.AppendLine("Chunks from the index at commit " + (status.IndexedCommitSha ?? "") + ".");
            int sectionsAdded = 0;
            foreach (CodeSearchResult result in relatedResults)
            {
                string section = FormatChunk(result.Record, result.Score);
                if (startState.ChangedPaths != null && startState.ChangedPaths.Contains(result.Record.Path))
                {
                    // The chunk is from the indexed commit, and its file changed before the start commit, so
                    // the checkout may hold different code at these lines.
                    section = section.TrimEnd() + "\n- Changed between the indexed commit and the start commit "
                        + startState.StartCommit + "; read the file in the checkout before relying on this chunk.\n";
                }

                // Related evidence never pushes the pack past its budget, except that when the assigned files
                // used the whole budget the top related result is still kept.
                if (builder.Length + section.Length > charBudget && (sectionsAdded > 0 || !hasAssigned))
                {
                    break;
                }

                builder.Append(section);
                sectionsAdded++;
            }

            return builder.ToString().TrimEnd() + "\n";
        }

        /// <summary>
        /// The single line a pack carries when no indexed chunk touches the mission's goal, named files or
        /// identifiers.
        /// </summary>
        internal static string NoRelevantChunkLine(CodeIndexStatus? status)
        {
            return "No relevant indexed chunk: nothing in the index at commit " + (status?.IndexedCommitSha ?? "")
                + " matches this mission's goal, named files or identifiers; read the files the mission names directly.";
        }

        private static ContextPackMetrics BuildContextPackMetrics(ContextPackResponse response, bool graphExpansionUsed, int vesselCount, bool fastPackFallbackUsed = false, long searchElapsedMs = 0, long summarizerElapsedMs = 0, long totalElapsedMs = 0)
        {
            List<string> includedFiles = response.Results
                .Select(r => r.Record?.Path ?? "")
                .Concat(response.GraphIncludedFiles ?? new List<string>())
                .Where(p => !String.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ContextPackMetrics
            {
                ResultCount = response.Results.Count,
                IncludedFileCount = includedFiles.Count,
                IncludedFiles = includedFiles,
                GraphExpansionUsed = graphExpansionUsed,
                FastPackFallbackUsed = fastPackFallbackUsed,
                WarningCount = response.Warnings.Count,
                IsSummarized = response.IsSummarized,
                PrestagedFileCount = response.PrestagedFiles.Count,
                EstimatedTokens = response.EstimatedTokens,
                VesselCount = vesselCount,
                SearchElapsedMs = searchElapsedMs,
                SummarizerElapsedMs = summarizerElapsedMs,
                TotalElapsedMs = totalElapsedMs
            };
        }

        private async Task<string> WriteContextPackAsync(string vesselId, string markdown, CancellationToken token)
        {
            string contextPackDirectory = Path.Combine(GetVesselIndexDirectory(vesselId), "context-packs");
            Directory.CreateDirectory(contextPackDirectory);
            string fileName = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".md";
            string path = Path.Combine(contextPackDirectory, fileName);
            await File.WriteAllTextAsync(path, markdown, new UTF8Encoding(false), token).ConfigureAwait(false);
            return path;
        }

        private async Task<string> WriteFleetContextPackAsync(string fleetId, string markdown, CancellationToken token)
        {
            string contextPackDirectory = Path.Combine(_Settings.CodeIndex.IndexDirectory, "fleets", fleetId, "context-packs");
            Directory.CreateDirectory(contextPackDirectory);
            string fileName = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".md";
            string path = Path.Combine(contextPackDirectory, fileName);
            await File.WriteAllTextAsync(path, markdown, new UTF8Encoding(false), token).ConfigureAwait(false);
            return path;
        }

        private int EstimateTokens(string markdown)
        {
            return (int)Math.Ceiling((markdown ?? "").Length / 4.0);
        }

        private sealed class GraphQueryContext
        {
            public CodeIndexStatus Status { get; }

            public List<CodeGraphSymbolRecord> Symbols { get; }

            public List<CodeGraphEdgeRecord> Edges { get; }

            public Dictionary<string, List<CodeGraphSymbolRecord>> SymbolLookup { get; }

            public Dictionary<string, List<CodeGraphEdgeRecord>> EdgesBySourceEndpoint { get; }

            public Dictionary<string, List<CodeGraphEdgeRecord>> EdgesByTargetEndpoint { get; }

            public List<string> Warnings { get; }

            public GraphQueryContext(
                CodeIndexStatus status,
                List<CodeGraphSymbolRecord> symbols,
                List<CodeGraphEdgeRecord> edges,
                Dictionary<string, List<CodeGraphSymbolRecord>> symbolLookup,
                Dictionary<string, List<CodeGraphEdgeRecord>> edgesBySourceEndpoint,
                Dictionary<string, List<CodeGraphEdgeRecord>> edgesByTargetEndpoint,
                List<string> warnings)
            {
                Status = status;
                Symbols = symbols;
                Edges = edges;
                SymbolLookup = symbolLookup;
                EdgesBySourceEndpoint = edgesBySourceEndpoint;
                EdgesByTargetEndpoint = edgesByTargetEndpoint;
                Warnings = warnings;
            }
        }

        private sealed class ContextPackStartRefState
        {
            public string? Ref { get; set; }

            public string? StartCommit { get; set; }

            public string? IndexedCommit { get; set; }

            public string? RepoPath { get; set; }

            public HashSet<string>? ChangedPaths { get; set; }
        }

        private sealed class ContextPackAssignedSection
        {
            public string Markdown { get; set; } = "";

            public List<string> MatchedPaths { get; } = new List<string>();

            public List<string> MissingPaths { get; } = new List<string>();

            public int ReadAtStartCount { get; set; }

            public List<string> Warnings { get; } = new List<string>();

            public List<string> TruncatedPaths { get; } = new List<string>();

            public void MarkTruncated(string path)
            {
                if (TruncatedPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
                TruncatedPaths.Add(path);
                Warnings.Add("context_pack_assigned_truncated: " + path + " is cut for budget; the pack says so and the captain reads the rest");
            }
        }

        private sealed class ContextPackSiblingSection
        {
            public string Markdown { get; set; } = "";

            public List<string> IncludedPaths { get; } = new List<string>();

            public List<string> MissingPaths { get; } = new List<string>();

            public List<string> MissingReasons { get; } = new List<string>();

            public List<string> TruncatedPaths { get; } = new List<string>();

            public List<string> Warnings { get; } = new List<string>();

            public void MarkMissing(string path, string reason)
            {
                MissingPaths.Add(path);
                MissingReasons.Add(path + ": " + reason);
            }
        }

        private sealed class GraphContextPackExpansion
        {
            public bool Used { get; set; }

            public string Markdown { get; set; } = "";

            public List<string> IncludedFiles { get; set; } = new List<string>();

            public List<string> Warnings { get; } = new List<string>();
        }

        private readonly struct ScoredSymbolMatch
        {
            public double Score { get; }

            public string Reason { get; }

            public ScoredSymbolMatch(double score, string reason)
            {
                Score = score;
                Reason = reason ?? "";
            }
        }

        private readonly struct GraphTraversalStep
        {
            public CodeGraphSymbolRecord Symbol { get; }

            public int Depth { get; }

            public GraphTraversalStep(CodeGraphSymbolRecord symbol, int depth)
            {
                Symbol = symbol;
                Depth = depth;
            }
        }

        private readonly struct GraphEdgeHop
        {
            public CodeGraphSymbolRecord Symbol { get; }

            public string Reason { get; }

            public double WeightBoost { get; }

            public GraphEdgeHop(CodeGraphSymbolRecord symbol, string reason, double weightBoost)
            {
                Symbol = symbol;
                Reason = reason ?? "";
                WeightBoost = weightBoost;
            }
        }

        private sealed class ImpactAccumulator
        {
            public CodeGraphSymbolRecord Symbol { get; }

            public double Score { get; set; } = 0;

            public int MinDepth { get; set; } = Int32.MaxValue;

            public int HitCount { get; set; } = 0;

            public List<string> Reasons { get; } = new List<string>();

            public ImpactAccumulator(CodeGraphSymbolRecord symbol)
            {
                Symbol = symbol;
            }
        }

        private sealed class AffectedTestAccumulator
        {
            public string Path { get; set; } = "";

            public string Symbol { get; set; } = "";

            public double Score { get; set; } = 0;

            public bool IsExplicitSignal { get; set; } = false;

            public int MinDepth { get; set; } = Int32.MaxValue;

            public List<string> Reasons { get; } = new List<string>();

            public AffectedTestAccumulator(string path)
            {
                Path = path ?? "";
            }
        }

        private sealed class LexicalRecordCacheEntry
        {
            public long Length { get; set; }

            public DateTime LastWriteUtc { get; set; }

            public DateTime LastUsedUtc { get; set; }

            public List<CodeIndexRecord> Records { get; set; } = new List<CodeIndexRecord>();
        }

        // The stored chunk shape without its embedding vector, so a text-only read skips the vector.
        private sealed class LexicalCodeIndexRecord
        {
            public string VesselId { get; set; } = "";

            public string Path { get; set; } = "";

            public string CommitSha { get; set; } = "";

            public string ContentHash { get; set; } = "";

            public string Language { get; set; } = "";

            public int StartLine { get; set; } = 1;

            public int EndLine { get; set; } = 1;

            public DateTime IndexedAtUtc { get; set; } = DateTime.UtcNow;

            public bool IsReferenceOnly { get; set; } = false;

            public string Content { get; set; } = "";
        }

        private sealed class CodeIndexActiveUpdate
        {
            public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

            public DateTime HeartbeatUtc { get; set; } = DateTime.UtcNow;

            public DateTime? LastEmbeddingBatchUtc { get; set; } = null;

            public string Stage { get; set; } = "starting";

            public int? ProgressDone { get; set; } = null;

            public int? ProgressTotal { get; set; } = null;
        }

        private string GetVesselIndexDirectory(string vesselId)
        {
            return Path.Combine(_Settings.CodeIndex.IndexDirectory, vesselId);
        }

        private string GetBaselineCacheDirectory(string vesselId)
        {
            return Path.Combine(GetVesselIndexDirectory(vesselId), "baseline-cache");
        }

        private string GetStatusPath(string vesselId)
        {
            return Path.Combine(GetVesselIndexDirectory(vesselId), "metadata.json");
        }

        /// <summary>
        /// The one enrollment rule for automatic refresh: an index update has run for the vessel,
        /// so its persisted status exists.
        /// </summary>
        private bool HasIndexStatus(string vesselId)
        {
            return File.Exists(GetStatusPath(vesselId));
        }

        private string GetChunksPath(string vesselId)
        {
            return Path.Combine(GetVesselIndexDirectory(vesselId), "chunks.jsonl");
        }

        private string GetSignaturesPath(string vesselId)
        {
            return Path.Combine(GetVesselIndexDirectory(vesselId), "signatures.jsonl");
        }

        private async Task<string> RunGitAsync(string workingDirectory, CancellationToken token, params string[] args)
        {
            // 16 MiB per stream: the largest output here is a rename-aware name-status listing between two commits.
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(workingDirectory, args), TimeSpan.FromSeconds(120))
            {
                OutputLimitBytes = 16 * 1024 * 1024
            };
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }
            if (result.TimedOut) throw new TimeoutException("git timed out after 120 seconds");
            if (result.Truncated)
                _Logging.Warn(_Header + "git " + String.Join(" ", args) + ": " + BoundedProcessRunner.DescribeAnomalies(result));

            if (result.ExitCode != 0)
            {
                string detail = !String.IsNullOrWhiteSpace(result.StandardError) ? result.StandardError.Trim() : result.StandardOutput.Trim();
                throw new InvalidOperationException("git failed (exit " + (result.ExitCode ?? -1) + "): " + detail);
            }

            return result.StandardOutput;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch
            {
            }
        }

        #endregion

        private sealed class BaselineCacheMetadata
        {
            public string IndexedCommitSha { get; set; } = "";
            public string MaterializedPath { get; set; } = "";
            public DateTime CachedAtUtc { get; set; } = DateTime.UtcNow;
            public int EstimatedTokens { get; set; }
            public bool IsSummarized { get; set; }
        }
    }
}

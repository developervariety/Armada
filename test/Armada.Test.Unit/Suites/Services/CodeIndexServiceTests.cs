namespace Armada.Test.Unit.Suites.Services
{
    using System.Diagnostics;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    /// <summary>
    /// Tests for Admiral-owned code indexing, lexical search, and context-pack generation.
    /// </summary>
    public class CodeIndexServiceTests : TestSuite
    {
        private static readonly JsonSerializerOptions _IndexJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        /// <summary>
        /// Suite name.
        /// </summary>
        public override string Name => "Code Index Service";

        /// <summary>
        /// Run all tests.
        /// </summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("Context manifest excludes numeric measurements and preserves versioned source paths", () =>
            {
                List<string> paths = ContextPackManifest.ExtractAssignedPaths(
                    "Host load average 23.38/22.20/12.31. Read src/v1.2/Packet.cs and 2024/07/Parser.cs.");
                AssertEqual(2, paths.Count, "Load averages must not consume an assigned-file slot.");
                AssertTrue(paths.Contains("src/v1.2/Packet.cs"), "Versioned source directories remain valid.");
                AssertTrue(paths.Contains("2024/07/Parser.cs"), "Numeric directories with a source file remain valid.");
                return Task.CompletedTask;
            });

            await RunTest("Unified query reuses the code index without query embeddings or implicit builds", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/Packet.cs"] = "public class Packet { public bool VerifyChecksum() => true; }"
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-context-query-");
                try
                {
                    using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(db, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient embeddings = new RecordingEmbeddingClient(new float[] { 1F, 0F, 0F });
                        CodeIndexService code = CreateService(db, dataRoot, embeddings, settings => settings.UseSemanticSearch = true);
                        ContextSearchService search = new ContextSearchService(db.Driver, code: code);
                        AuthContext caller = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, true, false, "test");
                        ContextSearchRequest request = new ContextSearchRequest { VesselId = vessel.Id, Query = "VerifyChecksum" };
                        ContextSearchResponse missing = await search.SearchAsync(caller, request).ConfigureAwait(false);
                        AssertFalse(missing.Sources.Single(source => source.Source == "code").Available, "An absent index is explicit");
                        AssertEqual(0, embeddings.CallCount, "An absent index triggers no embedding or build");
                        await code.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        int buildCalls = embeddings.CallCount;
                        AssertTrue(buildCalls > 0, "The fixture has a semantic index");
                        ContextSearchResponse result = await search.SearchAsync(caller, request).ConfigureAwait(false);
                        ContextSearchItem hit = result.Results.Single(item => item.Source == Armada.Core.Enums.ContextSearchSourceEnum.Code);
                        AssertContains("VerifyChecksum", hit.Text, "Actual source is returned");
                        AssertContains("src/Packet.cs:", hit.Reference, "Source line pointer is retained");
                        AssertEqual(repository.CommitSha, hit.Version, "Indexed commit is retained");
                        AssertEqual(buildCalls, embeddings.CallCount, "Unified recall makes no query embedding call");
                        AssertEqual("lexical", result.Sources.Single(source => source.Source == "code").SearchMode, "The unified query reports its actual search mode even for a semantic index");
                        ContextSearchResponse empty = await search.SearchAsync(caller, new ContextSearchRequest { VesselId = vessel.Id, Query = "absentxyz" }).ConfigureAwait(false);
                        AssertEqual(0, empty.Results.Count, "An absent code term stays empty");
                        AssertEqual("Fresh", empty.Sources.Single(source => source.Source == "code").Freshness, "Index freshness remains visible without hits");

                        await AppendCommitAsync(repository.Path, "src/Packet.cs", "public class Packet { public bool ValidateFrameLength() => true; }", "Rename the packet check").ConfigureAwait(false);
                        await code.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        ContextSearchResponse renamed = await search.SearchAsync(caller, new ContextSearchRequest { VesselId = vessel.Id, Query = "ValidateFrameLength" }).ConfigureAwait(false);
                        ContextSearchItem renamedHit = renamed.Results.Single(item => item.Source == Armada.Core.Enums.ContextSearchSourceEnum.Code);
                        AssertContains("ValidateFrameLength", renamedHit.Text, "A repeated query on the same service reads the updated index");
                        ContextSearchResponse retired = await search.SearchAsync(caller, request).ConfigureAwait(false);
                        AssertFalse(retired.Results.Any(item => item.Source == Armada.Core.Enums.ContextSearchSourceEnum.Code), "Code removed by the update is no longer returned");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("DisabledSetting_BlocksReadAndBuildOperationsBeforeRepositoryWork", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-disabled-");
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            configureCodeIndex: settings => settings.Enabled = false);

                        await AssertThrowsAsync<InvalidOperationException>(
                            () => service.GetStatusAsync("vsl_disabled"),
                            "status reads must honor CodeIndex.Enabled=false").ConfigureAwait(false);
                        await AssertThrowsAsync<InvalidOperationException>(
                            () => service.BuildContextPackAsync(new ContextPackRequest
                            {
                                VesselId = "vsl_disabled",
                                Goal = "must not execute"
                            }),
                            "context-pack builds must honor CodeIndex.Enabled=false").ConfigureAwait(false);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("GetStatusAsync_MissingRepository_ReportsMissingWithoutCloningOrChangingTheVessel", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-missing-repo-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        // Only a clonable repository URL: no local path and no working directory.
                        Vessel created = await testDb.Driver.Vessels.CreateAsync(new Vessel
                        {
                            Name = "code-index-missing-repo-" + Guid.NewGuid().ToString("N"),
                            RepoUrl = repository.Path,
                            DefaultBranch = "main"
                        }).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        string cloneTarget = Path.Combine(dataRoot, "repos", created.Name + ".git");
                        Vessel? before = await testDb.Driver.Vessels.ReadAsync(created.Id).ConfigureAwait(false);
                        AssertNotNull(before);

                        CodeIndexStatus status = await service.GetStatusAsync(created.Id).ConfigureAwait(false);

                        AssertFalse(Directory.Exists(cloneTarget), "a status read must not clone the repository");
                        Vessel? reread = await testDb.Driver.Vessels.ReadAsync(created.Id).ConfigureAwait(false);
                        AssertNotNull(reread);
                        AssertNull(reread!.LocalPath, "a status read must not record a local path");
                        AssertEqual(before!.LastUpdateUtc, reread.LastUpdateUtc, "a status read must not update the vessel row");
                        AssertEqual(CodeIndexStatus.RepositoryMissing, status.RepositoryState,
                            "a status read names the missing repository");
                        AssertNull(status.CurrentCommitSha, "no current commit without a repository");

                        // The explicit update is the action that clones the repository.
                        await service.UpdateAsync(created.Id).ConfigureAwait(false);
                        AssertTrue(Directory.Exists(cloneTarget), "an index update clones the missing repository");
                        CodeIndexStatus repaired = await service.GetStatusAsync(created.Id).ConfigureAwait(false);
                        AssertEqual(CodeIndexStatus.RepositoryAvailable, repaired.RepositoryState);
                        AssertEqual(repository.CommitSha, repaired.CurrentCommitSha);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync indexes eligible files and skips secrets and build outputs", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual(vessel.Id, status.VesselId);
                        AssertEqual(repository.CommitSha, status.IndexedCommitSha);
                        AssertEqual("Fresh", status.Freshness);
                        AssertEqual(2, status.DocumentCount);
                        AssertTrue(status.ChunkCount >= 2, "At least two chunks should be written");

                        string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
                        AssertTrue(File.Exists(chunksPath), "chunks.jsonl should exist");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);

                        AssertContains("CodeIndexTarget.cs", chunksJson);
                        AssertContains("usage.md", chunksJson);
                        AssertFalse(chunksJson.Contains("SHOULD_NOT_INDEX_SECRET", StringComparison.Ordinal), ".env content must not be indexed");
                        AssertFalse(chunksJson.Contains("SHOULD_NOT_INDEX_BUILD_OUTPUT", StringComparison.Ordinal), "bin output must not be indexed");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync returns required result metadata", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword",
                            Limit = 5,
                            IncludeContent = false
                        }).ConfigureAwait(false);

                        AssertEqual("Fresh", response.Status.Freshness);
                        AssertTrue(response.Results.Count > 0, "Search should return matches");

                        CodeSearchResult result = response.Results[0];
                        AssertEqual(vessel.Id, result.Record.VesselId);
                        AssertEqual("src/CodeIndexTarget.cs", result.Record.Path);
                        AssertEqual(repository.CommitSha, result.Record.CommitSha);
                        AssertFalse(String.IsNullOrWhiteSpace(result.Record.ContentHash), "Content hash should be present");
                        AssertEqual("csharp", result.Record.Language);
                        AssertTrue(result.Record.StartLine > 0, "Start line should be set");
                        AssertTrue(result.Record.EndLine >= result.Record.StartLine, "End line should be set");
                        AssertEqual("Fresh", result.Record.Freshness);
                        AssertEqual("", result.Record.Content);
                        AssertContains("SearchKeyword", result.Excerpt);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("BuildContextPackAsync returns dispatch-ready prestaged context", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse response = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "Implement behavior near SearchKeyword",
                            TokenBudget = 1200,
                            MaxResults = 4
                        }).ConfigureAwait(false);

                        AssertContains("# Armada Code Context Pack", response.Markdown);
                        AssertContains("Playbooks, vessel CLAUDE.md, and project CLAUDE.md rules win on conflict.", response.Markdown);
                        AssertContains("src/CodeIndexTarget.cs", response.Markdown);
                        AssertTrue(File.Exists(response.MaterializedPath), "Context pack markdown should be materialized");
                        AssertEqual(1, response.PrestagedFiles.Count);
                        AssertEqual(response.MaterializedPath, response.PrestagedFiles[0].SourcePath);
                        AssertEqual("_briefing/context-pack.md", response.PrestagedFiles[0].DestPath);
                        AssertTrue(response.EstimatedTokens > 0, "Estimated tokens should be set");
                        AssertTrue(response.Metrics.ResultCount > 0, "Metrics should include result count");
                        AssertEqual(1, response.Metrics.IncludedFileCount, "Metrics should count distinct included files");
                        AssertTrue(response.Metrics.IncludedFiles.Contains("src/CodeIndexTarget.cs"), "Metrics should list included file paths");
                        AssertFalse(response.Metrics.GraphExpansionUsed, "Context pack should report no graph expansion when none is used");
                        AssertEqual(1, response.Metrics.PrestagedFileCount, "Metrics should count prestaged file entries");
                        AssertEqual(response.EstimatedTokens, response.Metrics.EstimatedTokens, "Metrics should mirror estimated tokens");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
              }
            });

            await RunTest("BuildContextPackAsync puts the files the mission names ahead of ranked evidence", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["docs/guide.md"] = "# Guide\n\nRepair the widget parser. The widget parser repairs widget input. Widget parser repair notes for every widget.\n",
                    ["src/Widgets/WidgetParser.cs"] = "namespace Sample\n{\n    public class WidgetParser\n    {\n        public string Parse() => \"assigned file marker\";\n    }\n}\n"
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse response = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "Repair the widget parser. The widget parser repairs widget input. Compare with ../ReferenceLib/src/Codec.cs.",
                            AssignedPaths = new List<string> { "src/Widgets/WidgetParser.cs" },
                            TokenBudget = 1200,
                            MaxResults = 1
                        }).ConfigureAwait(false);

                        string body = File.ReadAllText(response.MaterializedPath);
                        AssertContains("Assigned files: src/Widgets/WidgetParser.cs (1 found, 0 not found).", body, "The header names the assigned manifest.");
                        int assignedAt = body.IndexOf("## Assigned files", StringComparison.Ordinal);
                        AssertTrue(assignedAt >= 0, "The pack has an assigned-files section.");
                        int markerAt = body.IndexOf("assigned file marker", StringComparison.Ordinal);
                        AssertTrue(markerAt > assignedAt, "The assigned file's content is in the assigned-files section.");
                        int evidenceAt = body.IndexOf("## Related evidence", StringComparison.Ordinal);
                        AssertTrue(evidenceAt < 0 || evidenceAt > markerAt, "Ranked evidence comes after the assigned files.");
                        AssertTrue(response.Metrics.IncludedFiles.Contains("src/Widgets/WidgetParser.cs"), "Metrics list the assigned file.");
                        AssertContains("Sibling inputs not in this pack (read them in the sibling checkout): ../ReferenceLib/src/Codec.cs.", body,
                            "The header names the sibling input the single-vessel index does not hold.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("BuildContextPackAsync reads cited sibling line windows from the declared sibling checkout and names what it left out", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/Widgets/WidgetParser.cs"] = "namespace Sample\n{\n    public class WidgetParser\n    {\n        public string Parse() => \"primary\";\n    }\n}\n"
                }).ConfigureAwait(false);
                StringBuilder codec = new StringBuilder();
                for (int line = 1; line <= 40; line++) codec.Append("// sibling-codec-line-" + line.ToString("D2") + "\n");
                TestRepository sibling = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/Codec.cs"] = codec.ToString()
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel siblingVessel = await CreateVesselAsync(testDb, sibling.Path).ConfigureAwait(false);
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        vessel.SiblingRepos = JsonSerializer.Serialize(new List<SiblingRepo>
                        {
                            new SiblingRepo { VesselRef = siblingVessel.Id, RelativePath = "../ReferenceLib" }
                        });
                        vessel = await testDb.Driver.Vessels.UpdateAsync(vessel).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse response = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "Audit the widget parser against ../ReferenceLib/src/Codec.cs:20-22, ../ReferenceLib/src/Missing.cs "
                                + "and ../OtherLib/src/Thing.cs.",
                            AssignedPaths = new List<string> { "src/Widgets/WidgetParser.cs" },
                            TokenBudget = 1200,
                            MaxResults = 1
                        }).ConfigureAwait(false);

                        string body = File.ReadAllText(response.MaterializedPath);
                        AssertContains("Sibling inputs in this pack: ../ReferenceLib/src/Codec.cs.", body, "The header names the sibling file the pack holds.");
                        AssertContains("Sibling inputs not in this pack (read them in the sibling checkout): ../ReferenceLib/src/Missing.cs, ../OtherLib/src/Thing.cs.", body,
                            "The header names each cited sibling path the pack does not hold.");
                        AssertContains("../ReferenceLib/src/Missing.cs: the file is not tracked at the sibling's HEAD " + sibling.CommitSha, body,
                            "An untracked sibling file is named with its reason.");
                        AssertContains("../OtherLib/src/Thing.cs: no declared sibling checkout leads this path", body,
                            "A path no declared sibling leads is named with its reason.");
                        int siblingAt = body.IndexOf("## Sibling files", StringComparison.Ordinal);
                        AssertTrue(siblingAt > body.IndexOf("## Assigned files", StringComparison.Ordinal), "Sibling files follow the assigned files.");
                        AssertContains("- Commit: " + sibling.CommitSha, body, "The sibling file names the commit it was read at.");
                        for (int line = 17; line <= 25; line++)
                            AssertContains(line + ": // sibling-codec-line-" + line.ToString("D2"), body, "The cited window and its context lines are in the pack.");
                        AssertFalse(body.Contains("sibling-codec-line-16", StringComparison.Ordinal), "Lines outside the cited window are left out.");
                        AssertFalse(body.Contains("sibling-codec-line-26", StringComparison.Ordinal), "Lines outside the cited window are left out.");
                        AssertTrue(response.Metrics.IncludedFiles.Contains("../ReferenceLib/src/Codec.cs"), "Metrics list the sibling file.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(sibling.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("ContextPackReportOnlyGoal reads contractions, report-delivery phrasing and commit duties the way the dispatch preview does", () =>
            {
                List<KeyValuePair<string, bool>> cases = new List<KeyValuePair<string, bool>>
                {
                    new KeyValuePair<string, bool>("READ-ONLY audit of src/Parser.cs. Do not commit the results; deliver one complete corrected report.", true),
                    new KeyValuePair<string, bool>("READ-ONLY audit of src/Parser.cs. Don't commit the results.", true),
                    new KeyValuePair<string, bool>("Read-only audit of src/Parser.cs. You won't commit the findings.", true),
                    new KeyValuePair<string, bool>("READ-ONLY audit of src/Parser.cs. It doesn\u2019t commit the results.", true),
                    new KeyValuePair<string, bool>("Report-only review of src/Parser.cs. Do not change files or commit the results.", true),
                    new KeyValuePair<string, bool>("Compare src/Parser.cs with the schema and deliver one complete corrected report in your final message.", true),
                    new KeyValuePair<string, bool>("Compare src/Parser.cs with the schema and return the findings report.", true),
                    new KeyValuePair<string, bool>("Compare src/Parser.cs with the schema. Put the report in your final message.", true),
                    new KeyValuePair<string, bool>("Fix src/Parser.cs and commit the fix.", false),
                    new KeyValuePair<string, bool>("READ-ONLY audit of src/Parser.cs, then commit the corrected census file.", false),
                    new KeyValuePair<string, bool>("This audit is not report-only: fix src/Parser.cs and commit the fix.", false),
                    new KeyValuePair<string, bool>("Fix the read-only property in src/Parser.cs.", false),
                    new KeyValuePair<string, bool>("Accept a report as runtime evidence while you fix src/Parser.cs.", false),
                    new KeyValuePair<string, bool>("", false)
                };
                foreach (KeyValuePair<string, bool> item in cases)
                {
                    AssertEqual(item.Value, ContextPackReportOnlyGoal.IsReportOnly(item.Key), item.Key);
                }
            });

            await RunTest("BuildContextPackAsync gives a report-only goal's assigned files the whole budget and states every cut", async () =>
            {
                StringBuilder big = new StringBuilder();
                big.Append("namespace Sample\n{\n    public class LedgerAudit\n    {\n");
                for (int line = 0; line < 60; line++)
                    big.Append("        // ledger-audit-marker-" + line.ToString("D2") + " keeps the audited body long enough\n");
                big.Append("    }\n}\n");
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/LedgerAudit.cs"] = big.ToString()
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse change = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "Fix the ledger audit in src/LedgerAudit.cs and commit the fix.",
                            TokenBudget = 1500,
                            MaxResults = 1
                        }).ConfigureAwait(false);
                        string changeBody = File.ReadAllText(change.MaterializedPath);
                        AssertContains("Truncated for budget (read them in full in the checkout): src/LedgerAudit.cs.", changeBody,
                            "A cut assigned body is named in the header.");
                        AssertTrue(change.Warnings.Any(warning => warning.StartsWith("context_pack_assigned_truncated: src/LedgerAudit.cs", StringComparison.Ordinal)),
                            "A cut assigned body raises a warning.");
                        AssertContains("Further chunks of src/LedgerAudit.cs are omitted for budget; read the file.", changeBody,
                            "The cut is stated beside the assigned body.");
                        AssertFalse(changeBody.Contains("ledger-audit-marker-59", StringComparison.Ordinal),
                            "A change goal keeps a quarter of the budget for ranked evidence, so the tail of the file is cut.");

                        ContextPackResponse report = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "READ-ONLY audit of src/LedgerAudit.cs. Do not commit the results; deliver one complete corrected report.",
                            TokenBudget = 1500,
                            MaxResults = 1
                        }).ConfigureAwait(false);
                        string reportBody = File.ReadAllText(report.MaterializedPath);
                        AssertContains("ledger-audit-marker-59", reportBody, "A report-only audit holds the whole assigned body.");
                        AssertFalse(reportBody.Contains("Truncated for budget", StringComparison.Ordinal), "Nothing is cut for the report-only audit.");
                        AssertFalse(report.Warnings.Any(warning => warning.StartsWith("context_pack_assigned_truncated", StringComparison.Ordinal)),
                            "No truncation warning is raised when nothing is cut.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("BuildContextPackAsync states in one line that no indexed chunk is relevant", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["docs/audit.md"] = "# Audit\n\nThe ordering of reports and the eviction notes are reviewed every quarter.\n",
                    ["src/Ledger.cs"] = "namespace Sample\n{\n    public class Ledger\n    {\n        public int Count() => 0;\n    }\n}\n"
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse response = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "Fix the GadgetRouterCache eviction and the ordering of reports",
                            FastPackOnly = true,
                            TokenBudget = 1200,
                            MaxResults = 4
                        }).ConfigureAwait(false);

                        string body = File.ReadAllText(response.MaterializedPath);
                        AssertContains("No relevant indexed chunk: nothing in the index at commit " + repository.CommitSha, body,
                            "The pack says in one line that nothing relevant is indexed.");
                        AssertFalse(body.Contains("reviewed every quarter", StringComparison.Ordinal), "Unrelated prose is not staged.");
                        AssertFalse(body.Contains("## Evidence", StringComparison.Ordinal), "No evidence section is staged.");
                        AssertEqual(0, response.Results.Count, "No result is reported as relevant.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("BuildContextPackAsync header names the indexed and start commits, states when they differ, and flags related chunks changed between them", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/Widgets/WidgetParser.cs"] = "namespace Sample\n{\n    public class WidgetParser\n    {\n        public string Parse() => \"indexed version marker\";\n    }\n}\n",
                    ["src/Widgets/WidgetParserCache.cs"] = "namespace Sample\n{\n    // Repair helper: caches the parser output.\n    public class WidgetParserCache\n    {\n        public string Read() => \"indexed cache marker\";\n    }\n}\n"
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        await AppendCommitAsync(
                            repository.Path,
                            "src/Widgets/WidgetParser.cs",
                            "namespace Sample\n{\n    public class WidgetParser\n    {\n        public string Parse() => \"start version marker\";\n    }\n}\n",
                            "Change the parser after indexing").ConfigureAwait(false);
                        await AppendCommitAsync(
                            repository.Path,
                            "src/Widgets/WidgetParserCache.cs",
                            "namespace Sample\n{\n    // Repair helper: caches the parser output.\n    public class WidgetParserCache\n    {\n        public string Read() => \"start cache marker\";\n    }\n}\n",
                            "Change the cache after indexing").ConfigureAwait(false);
                        string startSha = (await RunGitAsync(repository.Path, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                        ContextPackResponse response = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "Repair the parser in src/Widgets/WidgetParser.cs",
                            StartRef = startSha,
                            FastPackOnly = true,
                            TokenBudget = 1200,
                            MaxResults = 4
                        }).ConfigureAwait(false);

                        string body = File.ReadAllText(response.MaterializedPath);
                        AssertContains("Indexed commit (related evidence and assigned files taken from the index): " + repository.CommitSha, body,
                            "The header names the commit the related evidence reflects.");
                        AssertContains("Start commit (the mission checkout; assigned files marked as read at the start commit): " + startSha, body,
                            "The header names the commit the assigned files are read at.");
                        AssertContains("Start ref: " + startSha + " (" + startSha + ")", body, "The header names the start ref and its commit.");
                        AssertContains("src/Widgets/WidgetParserCache.cs:", body, "The related file is staged from the index.");
                        AssertContains("- Changed between the indexed commit and the start commit " + startSha, body,
                            "A related chunk whose file changed after the indexed commit is flagged.");
                        AssertContains("the indexed commit " + repository.CommitSha + " differs from the start commit " + startSha, body,
                            "The header states the commit mismatch.");
                        AssertContains("src/Widgets/WidgetParser.cs (read at the start commit)", body, "The changed assigned file is read at the start commit.");
                        AssertContains("start version marker", body, "The pack holds the start-commit content.");
                        AssertFalse(body.Contains("indexed version marker", StringComparison.Ordinal), "The out-of-date indexed content is not staged.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_UseSemanticSearchFalse_MatchesV1LexicalScoresForFixedCorpus", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = new List<CodeIndexRecord>
                        {
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "a.cs",
                                CommitSha = "abc",
                                ContentHash = "h1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "alpha beta gamma"
                            },
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "b.cs",
                                CommitSha = "abc",
                                ContentHash = "h2",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "alpha alpha beta"
                            }
                        };

                        ArmadaSettings settings = BuildSettings(dataRoot, ci =>
                        {
                            ci.UseSemanticSearch = false;
                        });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        CodeIndexService service = CreateService(testDb, dataRoot);
                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "alpha",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertEqual(2, response.Results.Count);
                        AssertEqual("b.cs", response.Results[0].Record.Path);
                        AssertEqual(10.0, response.Results[0].Score);
                        AssertEqual("a.cs", response.Results[1].Record.Path);
                        AssertEqual(9.0, response.Results[1].Score);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_SemanticBlending_OutranksLexicalNoiseWhenEmbeddingsAlign", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = new List<CodeIndexRecord>
                        {
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "noisy.cs",
                                CommitSha = "abc",
                                ContentHash = "n1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 10,
                                IsReferenceOnly = false,
                                Content = "SearchKeyword SearchKeyword SearchKeyword SearchKeyword SearchKeyword SearchKeyword",
                                EmbeddingVector = new float[] { 0F, 1F, 0F }
                            },
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "target.cs",
                                CommitSha = "abc",
                                ContentHash = "t1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 3,
                                IsReferenceOnly = false,
                                Content = "conceptual widget",
                                EmbeddingVector = new float[] { 1F, 0F, 0F }
                            }
                        };

                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F }),
                            ci => { ci.UseSemanticSearch = true; });

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertTrue(response.Results.Count >= 2, "Expected both chunks to rank");
                        AssertEqual("target.cs", response.Results[0].Record.Path);
                        AssertTrue(response.Results[0].Score > response.Results[1].Score, "Semantic target should outrank lexical noise");
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_DefaultOmits_ExplicitMcpDebugReturnsIndependentVectors", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = new List<CodeIndexRecord>
                        {
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "alpha.cs",
                                CommitSha = "abc",
                                ContentHash = "a1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "SearchKeyword alpha body",
                                EmbeddingVector = new float[] { 1F, 0F, 0F }
                            },
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "beta.cs",
                                CommitSha = "abc",
                                ContentHash = "b1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "SearchKeyword beta body",
                                EmbeddingVector = new float[] { 0F, 1F, 0F }
                            }
                        };

                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F }),
                            ci => { ci.UseSemanticSearch = true; });

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertEqual(2, response.Results.Count, "Both chunks should rank so semantic scoring is exercised");
                        foreach (CodeSearchResult result in response.Results)
                        {
                            AssertTrue(
                                result.Record.EmbeddingVector == null,
                                "Default search result record must not carry an EmbeddingVector");
                            AssertTrue(
                                !String.IsNullOrEmpty(result.Record.Content),
                                "IncludeContent=true should still return content alongside the dropped vector");
                        }

                        Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                        McpCodeIndexTools.Register(
                            (string name, string description, object schema, Func<JsonElement?, Task<object>> handler) => handlers[name] = handler,
                            service);

                        JsonElement defaultArgs = JsonSerializer.SerializeToElement(new
                        {
                            vesselId = vessel.Id,
                            query = "SearchKeyword",
                            limit = 10,
                            includeContent = true
                        });
                        string defaultJson = JsonSerializer.Serialize(await handlers["armada_code_search"](defaultArgs).ConfigureAwait(false));
                        AssertTrue(
                            !defaultJson.Contains("EmbeddingVector", StringComparison.OrdinalIgnoreCase),
                            "Default MCP search must not retain or serialize embedding vectors");

                        JsonElement debugArgs = JsonSerializer.SerializeToElement(new
                        {
                            vesselId = vessel.Id,
                            query = "SearchKeyword",
                            limit = 10,
                            includeContent = true,
                            includeEmbeddings = true
                        });
                        CodeSearchResponse debugResponse = (CodeSearchResponse)await handlers["armada_code_search"](debugArgs).ConfigureAwait(false);
                        AssertEqual(response.Query, debugResponse.Query, "Explicit debug search must preserve the query");
                        AssertEqual(response.Status.Freshness, debugResponse.Status.Freshness, "Explicit debug search must preserve status");
                        AssertEqual(response.Results.Count, debugResponse.Results.Count, "Explicit debug search must preserve the result count");
                        for (int i = 0; i < response.Results.Count; i++)
                        {
                            CodeSearchResult expected = response.Results[i];
                            CodeSearchResult actual = debugResponse.Results[i];
                            AssertEqual(expected.Record.Path, actual.Record.Path, "Explicit debug search must preserve ranking");
                            AssertEqual(expected.Score, actual.Score, "Explicit debug search must preserve scores");
                            AssertEqual(expected.Excerpt, actual.Excerpt, "Explicit debug search must preserve excerpts");
                            AssertEqual(expected.Record.VesselId, actual.Record.VesselId, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.CommitSha, actual.Record.CommitSha, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.ContentHash, actual.Record.ContentHash, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.Language, actual.Record.Language, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.StartLine, actual.Record.StartLine, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.EndLine, actual.Record.EndLine, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.Freshness, actual.Record.Freshness, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.IndexedAtUtc, actual.Record.IndexedAtUtc, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.IsReferenceOnly, actual.Record.IsReferenceOnly, "Explicit debug search must preserve metadata");
                            AssertEqual(expected.Record.Content, actual.Record.Content, "Explicit debug search must preserve requested content");
                            AssertTrue(actual.Record.EmbeddingVector != null, "Explicit MCP debug search must return the indexed vector");
                            AssertEqual(3, actual.Record.EmbeddingVector!.Length, "Debug vector length");
                            if (String.Equals(actual.Record.Path, "alpha.cs", StringComparison.Ordinal))
                            {
                                AssertEqual(1F, actual.Record.EmbeddingVector[0]);
                                AssertEqual(0F, actual.Record.EmbeddingVector[1]);
                            }
                            else
                            {
                                AssertEqual("beta.cs", actual.Record.Path);
                                AssertEqual(0F, actual.Record.EmbeddingVector[0]);
                                AssertEqual(1F, actual.Record.EmbeddingVector[1]);
                            }
                        }

                        AssertFalse(
                            ReferenceEquals(debugResponse.Results[0].Record.EmbeddingVector, debugResponse.Results[1].Record.EmbeddingVector),
                            "Different results must not share an embedding array");
                        debugResponse.Results[0].Record.EmbeddingVector![0] = 0F;

                        JsonElement boundedArgs = JsonSerializer.SerializeToElement(new
                        {
                            vesselId = vessel.Id,
                            query = "SearchKeyword",
                            limit = 1,
                            includeEmbeddings = true
                        });
                        CodeSearchResponse boundedResponse = (CodeSearchResponse)await handlers["armada_code_search"](boundedArgs).ConfigureAwait(false);
                        AssertEqual(1, boundedResponse.Results.Count, "Debug vectors must follow the normal result limit");
                        AssertEqual("alpha.cs", boundedResponse.Results[0].Record.Path);
                        AssertEqual(1F, boundedResponse.Results[0].Record.EmbeddingVector![0], "Response mutation must not change the stored vector");
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("BuildContextPackAsync_ResultRecords_DoNotCarryEmbeddingVectors", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = new List<CodeIndexRecord>
                        {
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "alpha.cs",
                                CommitSha = "abc",
                                ContentHash = "a1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "SearchKeyword alpha body",
                                EmbeddingVector = new float[] { 1F, 0F, 0F }
                            },
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "beta.cs",
                                CommitSha = "abc",
                                ContentHash = "b1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "SearchKeyword beta body",
                                EmbeddingVector = new float[] { 0F, 1F, 0F }
                            }
                        };

                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F }),
                            ci => { ci.UseSemanticSearch = true; });

                        // The context-pack response is held on a dispatched mission for the life
                        // of that mission. Before the bounding fix, every result record it carried
                        // shared the source float[] EmbeddingVector reference, so a single retained
                        // pack rooted one large array per result. Guard that escape path here.
                        ContextPackResponse pack = await service.BuildContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "SearchKeyword",
                            TokenBudget = 4000
                        }).ConfigureAwait(false);

                        AssertTrue(pack.Results.Count >= 2, "Expected both chunks to rank so the pack carries result records");
                        foreach (CodeSearchResult result in pack.Results)
                        {
                            AssertTrue(
                                result.Record.EmbeddingVector == null,
                                "Context-pack result record must not carry an EmbeddingVector; a retained pack must not root the index's vectors");
                            AssertTrue(
                                !String.IsNullOrEmpty(result.Record.Content),
                                "Context-pack records should still carry content alongside the dropped vector");
                        }
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchFleetAsync_ResultRecords_DoNotCarryEmbeddingVectors", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Fleet fleet = new Fleet("fleet-" + Guid.NewGuid().ToString("N"));
                        fleet = await testDb.Driver.Fleets.CreateAsync(fleet).ConfigureAwait(false);
                        string fleetId = fleet.Id;

                        Directory.CreateDirectory(Path.Combine(dataRoot, "repoA"));
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repoB"));

                        Vessel vesselA = new Vessel
                        {
                            Name = "fleet-vessel-a-" + Guid.NewGuid().ToString("N"),
                            RepoUrl = Path.Combine(dataRoot, "repoA"),
                            WorkingDirectory = Path.Combine(dataRoot, "repoA"),
                            DefaultBranch = "main",
                            FleetId = fleetId
                        };
                        vesselA = await testDb.Driver.Vessels.CreateAsync(vesselA).ConfigureAwait(false);

                        Vessel vesselB = new Vessel
                        {
                            Name = "fleet-vessel-b-" + Guid.NewGuid().ToString("N"),
                            RepoUrl = Path.Combine(dataRoot, "repoB"),
                            WorkingDirectory = Path.Combine(dataRoot, "repoB"),
                            DefaultBranch = "main",
                            FleetId = fleetId
                        };
                        vesselB = await testDb.Driver.Vessels.CreateAsync(vesselB).ConfigureAwait(false);

                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        foreach (Vessel vessel in new[] { vesselA, vesselB })
                        {
                            List<CodeIndexRecord> records = new List<CodeIndexRecord>
                            {
                                new CodeIndexRecord
                                {
                                    VesselId = vessel.Id,
                                    Path = "alpha.cs",
                                    CommitSha = "abc",
                                    ContentHash = "a1",
                                    Language = "csharp",
                                    StartLine = 1,
                                    EndLine = 5,
                                    IsReferenceOnly = false,
                                    Content = "SearchKeyword alpha body",
                                    EmbeddingVector = new float[] { 1F, 0F, 0F }
                                }
                            };
                            await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);
                        }

                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F }),
                            ci => { ci.UseSemanticSearch = true; });

                        // Fleet search aggregates per-vessel result records into one merged
                        // response; before the fix it rooted one vector per result across every
                        // vessel in the fleet. Guard the aggregation escape path.
                        FleetCodeSearchResponse response = await service.SearchFleetAsync(new FleetCodeSearchRequest
                        {
                            FleetId = fleetId,
                            Query = "SearchKeyword",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertEqual(2, response.Results.Count, "Both fleet vessels must contribute a result");
                        foreach (FleetCodeSearchResult result in response.Results)
                        {
                            AssertTrue(
                                result.Record.EmbeddingVector == null,
                                "Fleet search result record must not carry an EmbeddingVector; the merged response must not root the fleet's vectors");
                        }

                        Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                        McpCodeIndexTools.Register(
                            (string name, string description, object schema, Func<JsonElement?, Task<object>> handler) => handlers[name] = handler,
                            service);

                        JsonElement defaultArgs = JsonSerializer.SerializeToElement(new
                        {
                            fleetId,
                            query = "SearchKeyword",
                            limit = 10
                        });
                        string defaultJson = JsonSerializer.Serialize(await handlers["armada_fleet_code_search"](defaultArgs).ConfigureAwait(false));
                        AssertTrue(
                            !defaultJson.Contains("EmbeddingVector", StringComparison.OrdinalIgnoreCase),
                            "Default MCP fleet search must not retain or serialize embedding vectors");

                        JsonElement debugArgs = JsonSerializer.SerializeToElement(new
                        {
                            fleetId,
                            query = "SearchKeyword",
                            limit = 10,
                            includeContent = true,
                            includeEmbeddings = true
                        });
                        FleetCodeSearchResponse debugResponse = (FleetCodeSearchResponse)await handlers["armada_fleet_code_search"](debugArgs).ConfigureAwait(false);

                        AssertEqual(response.FleetId, debugResponse.FleetId, "Explicit fleet debug search must preserve fleet metadata");
                        AssertEqual(response.Query, debugResponse.Query, "Explicit fleet debug search must preserve the query");
                        AssertEqual(response.Results.Count, debugResponse.Results.Count, "Both fleet requests must return the same result count");
                        for (int i = 0; i < response.Results.Count; i++)
                        {
                            FleetCodeSearchResult expected = response.Results[i];
                            FleetCodeSearchResult actual = debugResponse.Results[i];
                            AssertEqual(expected.VesselId, actual.VesselId, "Explicit fleet debug search must preserve vessel ordering");
                            AssertEqual(expected.VesselName, actual.VesselName, "Explicit fleet debug search must preserve vessel metadata");
                            AssertEqual(expected.Score, actual.Score, "Explicit fleet debug search must preserve scores");
                            AssertEqual(expected.Excerpt, actual.Excerpt, "Explicit fleet debug search must preserve excerpts");
                            AssertEqual(expected.Record.VesselId, actual.Record.VesselId, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.Path, actual.Record.Path, "Explicit fleet debug search must preserve record ordering");
                            AssertEqual(expected.Record.CommitSha, actual.Record.CommitSha, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.ContentHash, actual.Record.ContentHash, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.Language, actual.Record.Language, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.StartLine, actual.Record.StartLine, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.EndLine, actual.Record.EndLine, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.Freshness, actual.Record.Freshness, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.IndexedAtUtc, actual.Record.IndexedAtUtc, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.IsReferenceOnly, actual.Record.IsReferenceOnly, "Explicit fleet debug search must preserve record metadata");
                            AssertEqual(expected.Record.Content, actual.Record.Content, "Explicit fleet debug search must preserve requested content");
                            AssertTrue(actual.Record.EmbeddingVector != null, "Explicit fleet debug search must return the indexed vector");
                            AssertEqual(1F, actual.Record.EmbeddingVector![0]);
                        }
                        AssertFalse(
                            ReferenceEquals(debugResponse.Results[0].Record.EmbeddingVector, debugResponse.Results[1].Record.EmbeddingVector),
                            "Different fleet results must not share an embedding array");
                        debugResponse.Results[0].Record.EmbeddingVector![0] = 0F;

                        JsonElement boundedArgs = JsonSerializer.SerializeToElement(new
                        {
                            fleetId,
                            query = "SearchKeyword",
                            limit = 1,
                            includeEmbeddings = true
                        });
                        FleetCodeSearchResponse boundedResponse = (FleetCodeSearchResponse)await handlers["armada_fleet_code_search"](boundedArgs).ConfigureAwait(false);
                        AssertEqual(1, boundedResponse.Results.Count, "Fleet debug vectors must follow the normal fleet result limit");
                        AssertEqual(1F, boundedResponse.Results[0].Record.EmbeddingVector![0], "Response mutation must not change the stored fleet vector");
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_RepeatedCycles_DoNotAccumulateEscapedVectors", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = new List<CodeIndexRecord>
                        {
                            new CodeIndexRecord
                            {
                                VesselId = vessel.Id,
                                Path = "alpha.cs",
                                CommitSha = "abc",
                                ContentHash = "a1",
                                Language = "csharp",
                                StartLine = 1,
                                EndLine = 5,
                                IsReferenceOnly = false,
                                Content = "SearchKeyword alpha body",
                                EmbeddingVector = new float[] { 1F, 0F, 0F }
                            }
                        };

                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F }),
                            ci => { ci.UseSemanticSearch = true; });

                        // Drive the search hot path repeatedly: the escaping payload must stay
                        // bounded across cycles (zero vectors escape every time), while the
                        // persisted index keeps scoring correctly (source vectors are untouched,
                        // so each cycle still ranks the chunk). This is the "after N cycles the
                        // retained vector count does not grow" regression guard.
                        int escapedVectorCount = 0;
                        for (int cycle = 0; cycle < 5; cycle++)
                        {
                            CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                            {
                                VesselId = vessel.Id,
                                Query = "SearchKeyword",
                                Limit = 10,
                                IncludeContent = true
                            }).ConfigureAwait(false);

                            AssertTrue(response.Results.Count >= 1, "Each cycle must still rank the chunk; scoring must survive the vector drop");
                            foreach (CodeSearchResult result in response.Results)
                            {
                                if (result.Record.EmbeddingVector != null) escapedVectorCount++;
                            }
                        }

                        AssertEqual(0, escapedVectorCount);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("CodeIndexRecord_EmbeddingVector_RoundTripsJson", () =>
            {
                CodeIndexRecord withVector = new CodeIndexRecord
                {
                    VesselId = "v1",
                    Path = "p.cs",
                    Content = "x",
                    EmbeddingVector = new float[] { 0.1F, -0.25F, 0.5F }
                };
                string json = JsonSerializer.Serialize(withVector, _IndexJsonOptions);
                CodeIndexRecord? parsed = JsonSerializer.Deserialize<CodeIndexRecord>(json, _IndexJsonOptions);
                AssertTrue(parsed != null, "Deserialize");
                AssertTrue(parsed!.EmbeddingVector != null && parsed.EmbeddingVector.Length == 3, "Vector length");
                AssertEqual(0.1F, parsed.EmbeddingVector![0]);
                AssertEqual(-0.25F, parsed.EmbeddingVector[1]);
                AssertEqual(0.5F, parsed.EmbeddingVector[2]);

                CodeIndexRecord nullVector = new CodeIndexRecord { VesselId = "v1", Path = "q.cs", Content = "y", EmbeddingVector = null };
                string jsonNull = JsonSerializer.Serialize(nullVector, _IndexJsonOptions);
                CodeIndexRecord? parsedNull = JsonSerializer.Deserialize<CodeIndexRecord>(jsonNull, _IndexJsonOptions);
                AssertTrue(parsedNull != null, "Deserialize null case");
                AssertTrue(parsedNull!.EmbeddingVector == null, "Vector stays null");

                CodeIndexRecord legacy = JsonSerializer.Deserialize<CodeIndexRecord>(
                    "{\"vesselId\":\"v1\",\"path\":\"z.cs\",\"content\":\"z\"}",
                    _IndexJsonOptions)!;
                AssertTrue(legacy.EmbeddingVector == null, "Missing property deserializes as null");
            });

            await RunTest("SearchAsync_QueryEmbeddingThrows_FallsBackToLexicalRanking", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = BuildSemanticBlendCorpus(vessel.Id);
                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        ThrowingEmbeddingClient throwing = new ThrowingEmbeddingClient(new InvalidOperationException("transient embed failure"));
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            throwing,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertEqual(1, throwing.CallCount, "query embedding should be attempted exactly once");
                        AssertEqual(1, response.Results.Count, "only the lexically-matching record should rank when semantic falls back");
                        AssertEqual("noisy.cs", response.Results[0].Record.Path);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_QueryEmbeddingReturnsEmptyArray_FallsBackToLexicalRanking", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = BuildSemanticBlendCorpus(vessel.Id);
                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        ConstantVectorEmbeddingClient empty = new ConstantVectorEmbeddingClient(Array.Empty<float>());
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            empty,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertEqual(1, response.Results.Count, "empty query vector must drop semantic blending entirely");
                        AssertEqual("noisy.cs", response.Results[0].Record.Path);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_QueryVectorLengthMismatch_RanksLexicallyOnly", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        List<CodeIndexRecord> records = BuildSemanticBlendCorpus(vessel.Id);
                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        await WritePersistedIndexAsync(settings, vessel, records).ConfigureAwait(false);

                        // Query vector has length 4; record vectors have length 3. ScoreRecord must downgrade to lexical.
                        ConstantVectorEmbeddingClient mismatched = new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F, 0F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            mismatched,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        AssertEqual(1, response.Results.Count, "length-mismatched query vector must not blend");
                        AssertEqual("noisy.cs", response.Results[0].Record.Path);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_LegacyChunksWithoutEmbeddingVectorField_LoadAndRankLexically", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Directory.CreateDirectory(Path.Combine(dataRoot, "repo"));
                        Vessel vessel = await CreateVesselAsync(testDb, Path.Combine(dataRoot, "repo")).ConfigureAwait(false);

                        ArmadaSettings settings = BuildSettings(dataRoot, ci => { ci.UseSemanticSearch = true; });
                        string indexDir = Path.Combine(settings.CodeIndex.IndexDirectory, vessel.Id);
                        Directory.CreateDirectory(indexDir);

                        CodeIndexStatus status = new CodeIndexStatus
                        {
                            VesselId = vessel.Id,
                            VesselName = vessel.Name,
                            DefaultBranch = vessel.DefaultBranch,
                            IndexedCommitSha = "deadbeef",
                            CurrentCommitSha = "deadbeef",
                            IndexedAtUtc = DateTime.UtcNow,
                            Freshness = "Fresh",
                            DocumentCount = 1,
                            ChunkCount = 2,
                            IndexDirectory = indexDir,
                            LastError = null
                        };
                        string metadataPath = Path.Combine(indexDir, "metadata.json");
                        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(status, _IndexJsonOptions)).ConfigureAwait(false);

                        // Hand-write JSONL entries that do NOT carry the embeddingVector property at all.
                        string chunksPath = Path.Combine(indexDir, "chunks.jsonl");
                        string aLine = "{\"vesselId\":\"" + vessel.Id + "\",\"path\":\"a.cs\",\"commitSha\":\"abc\","
                                       + "\"contentHash\":\"h1\",\"language\":\"csharp\",\"startLine\":1,\"endLine\":5,"
                                       + "\"isReferenceOnly\":false,\"content\":\"alpha beta gamma\"}";
                        string bLine = "{\"vesselId\":\"" + vessel.Id + "\",\"path\":\"b.cs\",\"commitSha\":\"abc\","
                                       + "\"contentHash\":\"h2\",\"language\":\"csharp\",\"startLine\":1,\"endLine\":5,"
                                       + "\"isReferenceOnly\":false,\"content\":\"alpha alpha beta\"}";
                        await File.WriteAllTextAsync(chunksPath, aLine + "\n" + bLine + "\n").ConfigureAwait(false);

                        ConstantVectorEmbeddingClient working = new ConstantVectorEmbeddingClient(new float[] { 1F, 0F, 0F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            working,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeSearchResponse response = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "alpha",
                            Limit = 10,
                            IncludeContent = true
                        }).ConfigureAwait(false);

                        // Even with semantic on + working query embedding, missing record vectors keep
                        // the score per record on the lexical-only branch -- bit-identical to V1.
                        AssertEqual(2, response.Results.Count);
                        AssertEqual("b.cs", response.Results[0].Record.Path);
                        AssertEqual(10.0, response.Results[0].Score);
                        AssertEqual("a.cs", response.Results[1].Record.Path);
                        AssertEqual(9.0, response.Results[1].Score);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_SemanticSearchOff_DoesNotInvokeEmbeddingClient", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient recording = new RecordingEmbeddingClient(new float[] { 1F, 0F, 0F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            recording,
                            ci => { ci.UseSemanticSearch = false; });

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual(0, recording.CallCount, "embedding client must not be called when UseSemanticSearch is false");
                        string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
                        AssertTrue(File.Exists(chunksPath), "chunks.jsonl should still be written");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("\"embeddingVector\":[", StringComparison.Ordinal),
                            "chunks must not carry embedding vectors when semantic search is disabled");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_SemanticSearchOn_PersistsEmbeddingVectorsToChunksJsonl", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        // Use values with exact binary representations so JSON shortest-form output is deterministic.
                        RecordingEmbeddingClient recording = new RecordingEmbeddingClient(new float[] { 0.5F, 0.25F, -0.125F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            recording,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertTrue(recording.CallCount >= status.ChunkCount,
                            "embedding client must be invoked at least once per chunk");
                        string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);
                        AssertContains("\"embeddingVector\":[0.5,0.25,-0.125]", chunksJson);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_StructuralChunking_DuplicateMethodIsIdenticalChunkAcrossFiles_LineWindowsAreNot", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/First.cs"] = DuplicateFixtures.FileWithTarget(prefixMembers: 9, suffixMembers: 2, seed: "alpha"),
                    ["src/Second.cs"] = DuplicateFixtures.FileWithTarget(prefixMembers: 5, suffixMembers: 6, seed: "beta")
                }).ConfigureAwait(false);
                string structuralRoot = NewTempDirectory("armada-code-index-data-");
                string windowRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);

                        CodeIndexService structural = CreateService(testDb, structuralRoot, new TokenHashEmbeddingClient(),
                            ci => { ci.UseSemanticSearch = true; ci.StructuralChunking = true; });
                        CodeIndexStatus structuralStatus = await structural.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        List<CodeIndexRecord> structuralRecords = await ReadChunkRecordsAsync(structuralStatus).ConfigureAwait(false);

                        CodeIndexService windows = CreateService(testDb, windowRoot, new TokenHashEmbeddingClient(),
                            ci => { ci.UseSemanticSearch = true; ci.StructuralChunking = false; });
                        CodeIndexStatus windowStatus = await windows.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        List<CodeIndexRecord> windowRecords = await ReadChunkRecordsAsync(windowStatus).ConfigureAwait(false);

                        // Identical chunk text embeds identically under any model; that is what lets two
                        // copies of a method meet at similarity 1.0.
                        List<CodeIndexRecord[]> structuralPairs = IdenticalCrossFilePairs(structuralRecords, "src/First.cs", "src/Second.cs");
                        AssertEqual(1, structuralPairs.Count, "structural chunking yields exactly one identical cross-file chunk pair");
                        AssertContains("MergeOverlappingRanges", structuralPairs[0][0].Content ?? "");
                        AssertTrue(Cosine(structuralPairs[0][0].EmbeddingVector!, structuralPairs[0][1].EmbeddingVector!) >= 0.999,
                            "the identical chunks carry identical persisted vectors");

                        AssertEqual(0, IdenticalCrossFilePairs(windowRecords, "src/First.cs", "src/Second.cs").Count,
                            "line windows cut the shared method differently in each file, so no chunk pair is identical");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(structuralRoot);
                    TryDeleteDirectory(windowRoot);
                }
            });

            await RunTest("FindDuplicatesAsync_GroupsTheSharedMethodAcrossFiles_AndReportsCoverage", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/First.cs"] = DuplicateFixtures.FileWithTarget(prefixMembers: 9, suffixMembers: 2, seed: "alpha"),
                    ["src/Second.cs"] = DuplicateFixtures.FileWithTarget(prefixMembers: 5, suffixMembers: 6, seed: "beta")
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot, new TokenHashEmbeddingClient(),
                            ci => { ci.UseSemanticSearch = true; ci.DuplicateSimilarityThreshold = 0.999; });

                        CodeDuplicateReport before = await service.FindDuplicatesAsync(new CodeDuplicateRequest { VesselId = vessel.Id }).ConfigureAwait(false);
                        AssertFalse(before.Available, "no comparison runs before the index exists");
                        AssertEqual("index_missing", before.UnavailableReason);
                        AssertEqual(0, before.Groups.Count);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        CodeDuplicateReport report = await service.FindDuplicatesAsync(new CodeDuplicateRequest { VesselId = vessel.Id }).ConfigureAwait(false);

                        AssertTrue(report.Available);
                        AssertTrue(report.SimilarityCompared);
                        AssertEqual("Fresh", report.Freshness);
                        AssertEqual(1, report.GroupCount, "only the shared method groups at a 0.999 threshold");
                        CodeDuplicateGroup group = report.Groups[0];
                        AssertTrue(group.IdenticalContent);
                        AssertEqual(2, group.Members.Count);
                        AssertEqual("src/First.cs", group.Members[0].Path);
                        AssertEqual("src/Second.cs", group.Members[1].Path);
                        AssertTrue(group.Members[0].StartLine != group.Members[1].StartLine, "the copies sit at different offsets");
                        AssertTrue(report.Coverage.ChunksCompared > 2);
                        AssertEqual(2, report.Coverage.FilesCompared);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("FindDuplicatesAsync_SemanticSearchOff_ComparesIdenticalContentAndWarns", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/First.cs"] = DuplicateFixtures.FileWithTarget(prefixMembers: 9, suffixMembers: 2, seed: "alpha"),
                    ["src/Second.cs"] = DuplicateFixtures.FileWithTarget(prefixMembers: 5, suffixMembers: 6, seed: "beta")
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        CodeDuplicateReport report = await service.FindDuplicatesAsync(new CodeDuplicateRequest { VesselId = vessel.Id }).ConfigureAwait(false);

                        AssertTrue(report.Available);
                        AssertFalse(report.SimilarityCompared);
                        AssertEqual(1, report.GroupCount, "the identical method still groups without vectors");
                        AssertTrue(report.Warnings.Any(w => w.Contains("only identical content was compared", StringComparison.Ordinal)),
                            "the report says the similarity pass did not run");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("GetStalenessRelevanceAsync_DocsOnlyChange_NotRelevant_SourceChange_Relevant", async () =>
            {
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    ["src/Thing.cs"] = "namespace S { public class Thing { public int N() => 1; } }\n",
                    ["docs/readme.md"] = "# hello\n"
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        // Fresh index: nothing stale, nothing relevant.
                        CodeIndexStalenessRelevance fresh = await service.GetStalenessRelevanceAsync(vessel.Id).ConfigureAwait(false);
                        AssertFalse(fresh.IsStale, "just indexed, not stale");
                        AssertFalse(fresh.IsRelevant, "a fresh index has no relevant staleness");

                        // A docs-only commit makes the index stale but NOT relevant.
                        await AppendCommitAsync(repository.Path, "docs/readme.md", "# hello\nmore docs\n", "docs only").ConfigureAwait(false);
                        CodeIndexStalenessRelevance docs = await service.GetStalenessRelevanceAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(docs.IsStale, "the docs commit made the index stale");
                        AssertFalse(docs.DiffUnavailable);
                        AssertEqual(1, docs.ChangedFileCount);
                        AssertEqual(0, docs.ChangedSourceFileCount, "a markdown change is not indexable source");
                        AssertFalse(docs.IsRelevant, "docs-only staleness is not relevant");

                        // A source commit makes it relevant.
                        await AppendCommitAsync(repository.Path, "src/Thing.cs", "namespace S { public class Thing { public int N() => 2; } }\n", "source change").ConfigureAwait(false);
                        CodeIndexStalenessRelevance src = await service.GetStalenessRelevanceAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(src.IsStale);
                        AssertTrue(src.ChangedSourceFileCount >= 1, "the .cs change is indexable source");
                        AssertTrue(src.IsRelevant, "a source change makes staleness relevant");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("NonAsciiFileName_ChangeIsRelevant_AndIncrementalUpdateReplacesItsRecords", async () =>
            {
                // Git C-quotes a non-ASCII name in name-status output unless it is read with -z.
                string cafe = "src/Café.cs";
                TestRepository repository = await CreateRepositoryWithFilesAsync(new Dictionary<string, string>
                {
                    [cafe] = "namespace S { public class Cafe { public int FirstRevisionMarker() => 1; } }\n",
                    ["src/Other.cs"] = "namespace S { public class Other { public int N() => 1; } }\n"
                }).ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        await AppendCommitAsync(repository.Path, cafe, "namespace S { public class Cafe { public int SecondRevisionMarker() => 2; } }\n", "edit the accented file").ConfigureAwait(false);

                        CodeIndexStalenessRelevance relevance = await service.GetStalenessRelevanceAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(relevance.IsStale, "the commit made the index stale");
                        AssertFalse(relevance.DiffUnavailable);
                        AssertEqual(1, relevance.ChangedFileCount);
                        AssertEqual(1, relevance.ChangedSourceFileCount, "the accented .cs file is indexable source");
                        AssertTrue(relevance.IsRelevant, "a change to the accented source file needs a refresh");

                        CodeIndexStatus second = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        List<CodeIndexRecord> records = await ReadChunkRecordsAsync(second).ConfigureAwait(false);
                        List<CodeIndexRecord> cafeRecords = records.Where(r => r.Path == cafe).ToList();
                        AssertTrue(cafeRecords.Count > 0, "the accented file keeps records under its real name");
                        AssertTrue(cafeRecords.Any(r => (r.Content ?? "").Contains("SecondRevisionMarker", StringComparison.Ordinal)),
                            "the accented file is re-indexed with its new content");
                        AssertFalse(records.Any(r => (r.Content ?? "").Contains("FirstRevisionMarker", StringComparison.Ordinal)),
                            "no stale record of the old content survives the incremental update");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_SemanticSearchOn_UsesEmbeddingBatchRequests", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        BatchRecordingEmbeddingClient recording = new BatchRecordingEmbeddingClient(new float[] { 0.25F, 0.5F, 1F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            recording,
                            ci =>
                            {
                                ci.UseSemanticSearch = true;
                                ci.EmbeddingBatchSize = 2;
                            });

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertTrue(status.ChunkCount > 1, "fixture should produce multiple chunks");
                        AssertTrue(recording.BatchCallCount > 0, "semantic indexing should use batched embedding calls");
                        AssertEqual(0, recording.SingleCallCount, "per-chunk fallback should not run when batch returns complete vectors");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_ReusesUnchangedChunkEmbeddings_AfterSmallCommit", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient first = new RecordingEmbeddingClient(new float[] { 0.5F, 0.25F, -0.125F });
                        CodeIndexService firstService = CreateService(
                            testDb,
                            dataRoot,
                            first,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeIndexStatus firstStatus = await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(firstStatus.ChunkCount > 1, "fixture should produce more than one chunk");
                        AssertTrue(first.CallCount >= firstStatus.ChunkCount, "first index should embed every chunk");

                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Usage\n\nThis document mentions context packs for mission briefs.\n\nSmall follow-up change.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Update one indexed file").ConfigureAwait(false);

                        RecordingEmbeddingClient second = new RecordingEmbeddingClient(new float[] { 0.75F, 0.125F, -0.5F });
                        CodeIndexService secondService = CreateService(
                            testDb,
                            dataRoot,
                            second,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual("Fresh", secondStatus.Freshness);
                        AssertTrue(secondStatus.ChunkCount >= firstStatus.ChunkCount, "second index should preserve unchanged chunks");
                        AssertTrue(second.CallCount < secondStatus.ChunkCount,
                            "second index should only embed chunks whose content was not already present");
                        AssertTrue(second.Inputs.Any(i => i.Contains("Small follow-up change", StringComparison.Ordinal)),
                            "changed chunk should be embedded");
                        AssertFalse(second.Inputs.Any(i => i.Contains("SearchKeyword", StringComparison.Ordinal)),
                            "unchanged source chunk should reuse its existing embedding");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_FirstIndex_NoPreviousRecords_EmbedsEveryChunkContent", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient recording = new RecordingEmbeddingClient(new float[] { 0.125F, 0.25F, 0.5F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            recording,
                            ci => { ci.UseSemanticSearch = true; });

                        // First index has no previousRecords; BuildReusableVectors(null) -> empty dict, so every chunk goes to the embedder.
                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertTrue(status.ChunkCount > 0, "fixture should produce at least one chunk");
                        AssertEqual(status.ChunkCount, recording.CallCount,
                            "with no reusable vectors every chunk must be embedded exactly once");
                        AssertTrue(recording.Inputs.Any(i => i.Contains("SearchKeyword", StringComparison.Ordinal)),
                            "C# fixture chunk should be embedded");
                        AssertTrue(recording.Inputs.Any(i => i.Contains("context packs", StringComparison.Ordinal)),
                            "docs fixture chunk should be embedded");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_PriorIndexHasOnlyEmptyVectors_SecondRunEmbedsEveryChunkAgain", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);

                        // First index: embedding client returns empty vectors so persisted records carry no embedding data.
                        ConstantVectorEmbeddingClient emptyEmbedder = new ConstantVectorEmbeddingClient(Array.Empty<float>());
                        CodeIndexService firstService = CreateService(
                            testDb,
                            dataRoot,
                            emptyEmbedder,
                            ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus firstStatus = await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(firstStatus.ChunkCount > 0, "fixture should produce at least one chunk");

                        // Touch an indexed file and commit so CanReusePersistedIndex (commit-sha match) does not short-circuit.
                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Usage\n\nThis document mentions context packs for mission briefs.\n\nMinor edit to bump commit sha.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Bump commit").ConfigureAwait(false);

                        // Second index: now use a real embedder. Previous records all have null/empty vectors,
                        // so canReuseEmbeddings is false and BuildReusableVectors receives null. Every chunk must be embedded.
                        RecordingEmbeddingClient recording = new RecordingEmbeddingClient(new float[] { 0.5F, 0.25F, -0.125F });
                        CodeIndexService secondService = CreateService(
                            testDb,
                            dataRoot,
                            recording,
                            ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual(secondStatus.ChunkCount, recording.CallCount,
                            "empty prior vectors must not be reused; every chunk should be re-embedded");
                        string chunksPath = Path.Combine(secondStatus.IndexDirectory, "chunks.jsonl");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);
                        AssertContains("\"embeddingVector\":[0.5,0.25,-0.125]", chunksJson);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_AllSourceContentRewritten_PreviousVectorsDoNotMatch_AllChunksReEmbedded", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient first = new RecordingEmbeddingClient(new float[] { 0.25F, 0.5F, 0.75F });
                        CodeIndexService firstService = CreateService(
                            testDb,
                            dataRoot,
                            first,
                            ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus firstStatus = await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(firstStatus.ChunkCount > 0, "first index should produce chunks with vectors");
                        AssertTrue(first.CallCount >= firstStatus.ChunkCount, "first index should embed every chunk");

                        // Completely rewrite the indexed files so every new chunk hashes differently from prior records.
                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "src", "CodeIndexTarget.cs"),
                            "namespace Sample\n{\n    public class CodeIndexTarget\n    {\n        public string CompletelyDifferentToken() => \"new evidence corpus\";\n    }\n}\n").ConfigureAwait(false);
                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Different\n\nUnrelated guidance about totally separate things and unrelated narrative content.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Rewrite all indexed content").ConfigureAwait(false);

                        RecordingEmbeddingClient second = new RecordingEmbeddingClient(new float[] { -0.5F, 0.0625F, 0.375F });
                        CodeIndexService secondService = CreateService(
                            testDb,
                            dataRoot,
                            second,
                            ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertTrue(secondStatus.ChunkCount > 0, "second index should produce chunks");
                        AssertEqual(secondStatus.ChunkCount, second.CallCount,
                            "non-matching reusable vectors must not satisfy any new chunk; embedder must be called for every chunk");
                        AssertFalse(second.Inputs.Any(i => i.Contains("SearchKeyword", StringComparison.Ordinal)),
                            "old chunk content should not appear in the second-run embedder inputs after a full rewrite");
                        AssertTrue(second.Inputs.Any(i => i.Contains("CompletelyDifferentToken", StringComparison.Ordinal)),
                            "new chunk content should be embedded on the second run");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_EmbeddingModelChange_SameCommit_ReplacesEveryVector", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient first = new RecordingEmbeddingClient(new float[] { 0.5F, 0.25F, -0.125F });
                        CodeIndexService firstService = CreateService(testDb, dataRoot, first,
                            ci => { ci.UseSemanticSearch = true; ci.EmbeddingModel = "model-a"; });
                        CodeIndexStatus firstStatus = await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        AssertTrue(firstStatus.ChunkCount > 1, "fixture should produce more than one chunk");

                        RecordingEmbeddingClient second = new RecordingEmbeddingClient(new float[] { 0.75F, 0.125F, -0.5F });
                        CodeIndexService secondService = CreateService(testDb, dataRoot, second,
                            ci => { ci.UseSemanticSearch = true; ci.EmbeddingModel = "model-b"; });
                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual(firstStatus.IndexedCommitSha, secondStatus.IndexedCommitSha, "the model switch must happen on the same commit");
                        AssertEqual(secondStatus.ChunkCount, second.CallCount,
                            "every chunk must be embedded again by the new model");
                        string chunksJson = await File.ReadAllTextAsync(Path.Combine(secondStatus.IndexDirectory, "chunks.jsonl")).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("[0.5,0.25,-0.125]", StringComparison.Ordinal),
                            "no vector from the previous model may remain in the index");
                        AssertEqual("model-b", secondStatus.EmbeddingModel);
                        AssertEqual("Complete", secondStatus.EmbeddingState);
                        AssertEqual(secondStatus.ChunkCount, secondStatus.EmbeddedChunkCount);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_EmbeddingModelChange_OneChangedFile_ReplacesUnchangedFileVectors", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient first = new RecordingEmbeddingClient(new float[] { 0.5F, 0.25F, -0.125F });
                        CodeIndexService firstService = CreateService(testDb, dataRoot, first,
                            ci => { ci.UseSemanticSearch = true; ci.EmbeddingModel = "model-a"; });
                        await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Usage\n\nThis document mentions context packs for mission briefs.\n\nOne changed file.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Change one indexed file").ConfigureAwait(false);

                        RecordingEmbeddingClient second = new RecordingEmbeddingClient(new float[] { 0.75F, 0.125F, -0.5F });
                        CodeIndexService secondService = CreateService(testDb, dataRoot, second,
                            ci => { ci.UseSemanticSearch = true; ci.EmbeddingModel = "model-b"; });
                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertTrue(second.Inputs.Any(i => i.Contains("SearchKeyword", StringComparison.Ordinal)),
                            "the unchanged file must be embedded again by the new model");
                        AssertEqual(secondStatus.ChunkCount, second.CallCount, "every chunk must be embedded by the new model");
                        string chunksJson = await File.ReadAllTextAsync(Path.Combine(secondStatus.IndexDirectory, "chunks.jsonl")).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("[0.5,0.25,-0.125]", StringComparison.Ordinal),
                            "no vector from the previous model may remain on an unchanged file");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_EmbeddingDimensionChange_ReplacesVectorsOfTheOldLength", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient first = new RecordingEmbeddingClient(new float[] { 0.5F, 0.25F, -0.125F });
                        CodeIndexService firstService = CreateService(testDb, dataRoot, first, ci => { ci.UseSemanticSearch = true; });
                        await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Usage\n\nThis document mentions context packs for mission briefs.\n\nDimension change.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Change one indexed file").ConfigureAwait(false);

                        RecordingEmbeddingClient second = new RecordingEmbeddingClient(new float[] { 0.75F, 0.125F, -0.5F, 0.25F });
                        CodeIndexService secondService = CreateService(testDb, dataRoot, second, ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        string chunksJson = await File.ReadAllTextAsync(Path.Combine(secondStatus.IndexDirectory, "chunks.jsonl")).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("[0.5,0.25,-0.125]", StringComparison.Ordinal),
                            "a vector of the old length must not stay beside vectors of the new length");
                        AssertEqual(4, secondStatus.EmbeddingDimensions);
                        AssertEqual("Complete", secondStatus.EmbeddingState);
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_EmbeddingFailureThenRecovery_SameCommit_RetriesOnlyMissingVectors", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        SelectiveFailingEmbeddingClient failing = new SelectiveFailingEmbeddingClient(
                            new float[] { 0.5F, 0.25F, -0.125F }, "context packs");
                        CodeIndexService firstService = CreateService(testDb, dataRoot, failing, ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus firstStatus = await firstService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual("Fresh", firstStatus.Freshness, "lexical freshness is independent of embedding completeness");
                        AssertEqual("Incomplete", firstStatus.EmbeddingState, "a failed chunk must not be reported as a complete embedding set");
                        AssertTrue(firstStatus.MissingEmbeddingCount > 0, "the failed chunk must be counted as missing");
                        CodeIndexStatus reported = await firstService.GetStatusAsync(vessel.Id).ConfigureAwait(false);
                        AssertEqual("Incomplete", reported.EmbeddingState, "status reads must report the missing vectors");
                        AssertEqual(firstStatus.MissingEmbeddingCount, reported.MissingEmbeddingCount);

                        RecordingEmbeddingClient recovered = new RecordingEmbeddingClient(new float[] { 0.75F, 0.125F, -0.5F });
                        CodeIndexService secondService = CreateService(testDb, dataRoot, recovered, ci => { ci.UseSemanticSearch = true; });
                        CodeIndexStatus secondStatus = await secondService.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual(firstStatus.IndexedCommitSha, secondStatus.IndexedCommitSha, "the retry must happen on the same commit");
                        AssertEqual(firstStatus.MissingEmbeddingCount, recovered.CallCount, "only the missing chunks may be embedded again");
                        AssertTrue(recovered.Inputs.All(i => i.Contains("context packs", StringComparison.Ordinal)),
                            "valid vectors must be reused, not embedded again");
                        AssertEqual("Complete", secondStatus.EmbeddingState);
                        AssertEqual(0, secondStatus.MissingEmbeddingCount);
                        AssertEqual(secondStatus.ChunkCount, secondStatus.EmbeddedChunkCount);

                        RecordingEmbeddingClient idle = new RecordingEmbeddingClient(new float[] { 0.75F, 0.125F, -0.5F });
                        CodeIndexService thirdService = CreateService(testDb, dataRoot, idle, ci => { ci.UseSemanticSearch = true; });
                        await thirdService.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        AssertEqual(0, idle.CallCount, "a complete index on the same commit must not call the provider again");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_SemanticSearchOn_PerChunkEmbeddingFailureDoesNotAbortUpdate", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        ThrowingEmbeddingClient throwing = new ThrowingEmbeddingClient(new InvalidOperationException("downstream embedder is sad"));
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            throwing,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertTrue(status.ChunkCount > 0, "chunk count should still be populated");
                        AssertEqual("Fresh", status.Freshness);
                        string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
                        AssertTrue(File.Exists(chunksPath), "chunks.jsonl must still be written despite per-chunk embedding failures");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("\"embeddingVector\":[", StringComparison.Ordinal),
                            "no embeddingVector array should be persisted when every embed call throws");
                        AssertTrue(throwing.CallCount >= status.ChunkCount,
                            "embedder should have been attempted once per chunk before failure swallowed");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_SemanticSearchOn_EmbeddingClientReturnsEmpty_LeavesVectorNull", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        ConstantVectorEmbeddingClient empty = new ConstantVectorEmbeddingClient(Array.Empty<float>());
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            empty,
                            ci => { ci.UseSemanticSearch = true; });

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("\"embeddingVector\":[", StringComparison.Ordinal),
                            "empty embedding response must not produce an embedding vector array");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("UpdateAsync_SemanticSearchOnButClientNull_CompletesWithoutEmbeddings", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-data-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        // No embedding client passed in; flag is on. Service must still run cleanly.
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            embeddingClient: null,
                            configureCodeIndex: ci => { ci.UseSemanticSearch = true; });

                        CodeIndexStatus status = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        AssertEqual("Fresh", status.Freshness);
                        string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
                        string chunksJson = await File.ReadAllTextAsync(chunksPath).ConfigureAwait(false);
                        AssertFalse(chunksJson.Contains("\"embeddingVector\":[", StringComparison.Ordinal),
                            "no embedding client means no vectors persisted, even with the flag on");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("WarmBaselineCacheAsync_ThenTryGetCachedContextPackAsync_ReturnsCacheHit", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-cache-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackRequest request = new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any mission goal"
                        };

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(request).ConfigureAwait(false);

                        AssertTrue(cached != null, "Cache hit should return a non-null response");
                        AssertTrue(cached!.Metrics.CacheHit, "Metrics.CacheHit should be true for a cache hit");
                        AssertFalse(String.IsNullOrWhiteSpace(cached.Metrics.CacheKey), "Metrics.CacheKey should be the indexed commit SHA");
                        AssertEqual(repository.CommitSha, cached.Metrics.CacheKey);
                        AssertFalse(String.IsNullOrWhiteSpace(cached.Markdown), "Cached markdown should not be empty");
                        AssertTrue(File.Exists(cached.MaterializedPath), "Cached materialized path should exist on disk");
                        AssertEqual(1, cached.PrestagedFiles.Count, "Cached response should include one prestaged file");
                        AssertEqual("_briefing/context-pack.md", cached.PrestagedFiles[0].DestPath);
                        AssertEqual(cached.MaterializedPath, cached.PrestagedFiles[0].SourcePath);
                        AssertTrue(cached.EstimatedTokens > 0, "Cached response should have positive estimated token count");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("TryGetCachedContextPackAsync_BeforeWarm_ReturnsCacheMiss", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-cache-miss-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);

                        AssertTrue(cached == null, "Cache should miss before WarmBaselineCacheAsync is called");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("TryGetCachedContextPackAsync_AfterCommitShaChange_ReturnsCacheMiss", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-sha-change-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        // Advance the commit so the index is stale relative to the cached SHA.
                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Usage\n\nUpdated content to bump the commit sha.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Bump commit for cache-invalidation test").ConfigureAwait(false);

                        // Re-index so IndexedCommitSha changes.
                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);

                        // Cache metadata still references the old SHA; new indexed SHA differs -> cache miss.
                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);

                        AssertTrue(cached == null, "Cache should miss after indexed commit SHA changes");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("WarmBaselineCacheAsync_CalledTwice_SecondCallIsNoOp", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-warm-noop-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        string cacheDir = Path.Combine(
                            dataRoot, "code-index", vessel.Id, "baseline-cache");
                        string packPath = Path.Combine(cacheDir, "baseline-pack.md");

                        DateTime firstWriteTime = File.GetLastWriteTimeUtc(packPath);

                        // Second warm-up should detect the existing valid cache and skip regeneration.
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        DateTime secondWriteTime = File.GetLastWriteTimeUtc(packPath);

                        AssertEqual(firstWriteTime, secondWriteTime, "Second warm-up should not overwrite the cached pack file");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("WarmBaselineCacheAsync_NullOrWhitespaceVesselId_Throws", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-warm-arg-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await AssertThrowsAsync<ArgumentNullException>(
                            () => service.WarmBaselineCacheAsync(null!),
                            "null vesselId must throw").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentNullException>(
                            () => service.WarmBaselineCacheAsync("   "),
                            "whitespace vesselId must throw").ConfigureAwait(false);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("TryGetCachedContextPackAsync_NullRequestOrVesselId_Throws", async () =>
            {
                string dataRoot = NewTempDirectory("armada-code-index-get-arg-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await AssertThrowsAsync<ArgumentNullException>(
                            () => service.TryGetCachedContextPackAsync(null!),
                            "null request must throw").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentNullException>(
                            () => service.TryGetCachedContextPackAsync(new ContextPackRequest { VesselId = "  ", Goal = "g" }),
                            "whitespace VesselId must throw").ConfigureAwait(false);
                    }
                }
                finally
                {
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("WarmBaselineCacheAsync_VesselNeverIndexed_NoOpsAndLeavesNoCache", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-warm-noindex-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        // No UpdateAsync call: status has no IndexedCommitSha, so warm-up must short-circuit.
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        string cacheDir = Path.Combine(dataRoot, "code-index", vessel.Id, "baseline-cache");
                        AssertFalse(Directory.Exists(cacheDir), "No cache directory should be created when the vessel was never indexed");

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);
                        AssertTrue(cached == null, "Cache must miss when there is no indexed commit SHA");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("TryGetCachedContextPackAsync_CorruptMetadataJson_ReturnsCacheMiss", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-corrupt-meta-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        string metadataPath = Path.Combine(
                            dataRoot, "code-index", vessel.Id, "baseline-cache", "baseline-metadata.json");
                        AssertTrue(File.Exists(metadataPath), "Warm-up should have written cache metadata");
                        await File.WriteAllTextAsync(metadataPath, "{ this is not valid json").ConfigureAwait(false);

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);

                        AssertTrue(cached == null, "Corrupt metadata JSON must be swallowed and treated as a cache miss");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("TryGetCachedContextPackAsync_MaterializedPackFileMissing_ReturnsCacheMiss", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-missing-pack-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        // Metadata stays valid but the materialized pack file is gone (e.g. cleaned externally).
                        string packPath = Path.Combine(
                            dataRoot, "code-index", vessel.Id, "baseline-cache", "baseline-pack.md");
                        AssertTrue(File.Exists(packPath), "Warm-up should have written the pack file");
                        File.Delete(packPath);

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);

                        AssertTrue(cached == null, "Missing materialized pack file must be treated as a cache miss");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("WarmBaselineCacheAsync_AfterShaChange_ReWarmRebuildsCacheForNewSha", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-rewarm-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        await File.WriteAllTextAsync(
                            Path.Combine(repository.Path, "docs", "usage.md"),
                            "# Usage\n\nUpdated content to bump the commit sha for re-warm.\n").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "add", ".").ConfigureAwait(false);
                        await RunGitAsync(repository.Path, "commit", "-m", "Bump commit for re-warm test").ConfigureAwait(false);
                        string newSha = (await RunGitAsync(repository.Path, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                        AssertNotEqual(repository.CommitSha, newSha, "Test setup should produce a different commit SHA");

                        CodeIndexStatus reindexed = await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        AssertEqual(newSha, reindexed.IndexedCommitSha, "Re-index should record the new commit SHA");

                        // Re-warm against the new SHA, then the cache should hit and key on the new SHA.
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);

                        AssertTrue(cached != null, "Re-warm after a SHA change should produce a fresh cache hit");
                        AssertTrue(cached!.Metrics.CacheHit, "Re-warmed response should report a cache hit");
                        AssertEqual(newSha, cached.Metrics.CacheKey, "Cache key must track the new indexed commit SHA");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("WarmBaselineCacheAsync_CorruptExistingMetadata_RegeneratesValidCache", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-regen-meta-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        CodeIndexService service = CreateService(testDb, dataRoot);

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        // Corrupt the existing metadata so the warm-up cannot confirm a valid cache and must regenerate.
                        string metadataPath = Path.Combine(
                            dataRoot, "code-index", vessel.Id, "baseline-cache", "baseline-metadata.json");
                        await File.WriteAllTextAsync(metadataPath, "<<<corrupt>>>").ConfigureAwait(false);

                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);

                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "any goal"
                        }).ConfigureAwait(false);

                        AssertTrue(cached != null, "Warm-up over corrupt metadata should regenerate a usable cache");
                        AssertTrue(cached!.Metrics.CacheHit, "Regenerated cache should report a cache hit");
                        AssertEqual(repository.CommitSha, cached.Metrics.CacheKey, "Regenerated cache should key on the indexed commit SHA");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("SearchAsync_NeverIndexedVessel_CreatesNoIndexAndCallsNoEmbeddingProvider", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-search-noindex-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient embeddingClient = new RecordingEmbeddingClient(new[] { 1F, 0F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            embeddingClient,
                            settings => settings.UseSemanticSearch = true);
                        string vesselIndexDirectory = Path.Combine(dataRoot, "code-index", vessel.Id);

                        CodeSearchResponse search = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword"
                        }).ConfigureAwait(false);

                        AssertFalse(Directory.Exists(vesselIndexDirectory), "search must not create an index for a never-indexed vessel");
                        AssertEqual(0, embeddingClient.CallCount, "search on a never-indexed vessel must send nothing to the embedding provider");
                        AssertFalse(search.Available, "a search that did not run must say so");
                        AssertEqual(CodeSearchResponse.NotIndexedReason, search.UnavailableReason);
                        AssertFalse(String.IsNullOrWhiteSpace(search.Message), "the not-indexed response must explain itself");
                        AssertEqual("Missing", search.Status.Freshness);
                        AssertFalse(await service.IsIndexedAsync(vessel.Id).ConfigureAwait(false), "search must not enroll the vessel");

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        int callsAfterUpdate = embeddingClient.CallCount;
                        CodeSearchResponse indexedSearch = await service.SearchAsync(new CodeSearchRequest
                        {
                            VesselId = vessel.Id,
                            Query = "SearchKeyword"
                        }).ConfigureAwait(false);

                        AssertTrue(indexedSearch.Available, "an indexed vessel searches normally");
                        AssertNull(indexedSearch.UnavailableReason);
                        AssertTrue(indexedSearch.Results.Count > 0, "an indexed vessel returns matches");
                        AssertEqual(callsAfterUpdate + 1, embeddingClient.CallCount, "an indexed search embeds only its query");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });

            await RunTest("BuildContextPackAsync_NeverIndexedVessel_ReturnsNamedUnavailablePackAndCreatesNoIndex", async () =>
            {
                TestRepository repository = await CreateRepositoryAsync().ConfigureAwait(false);
                string dataRoot = NewTempDirectory("armada-code-index-pack-noindex-");

                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await CreateVesselAsync(testDb, repository.Path).ConfigureAwait(false);
                        RecordingEmbeddingClient embeddingClient = new RecordingEmbeddingClient(new[] { 1F, 0F });
                        CodeIndexService service = CreateService(
                            testDb,
                            dataRoot,
                            embeddingClient,
                            settings => settings.UseSemanticSearch = true);
                        string vesselIndexDirectory = Path.Combine(dataRoot, "code-index", vessel.Id);
                        ContextPackRequest request = new ContextPackRequest
                        {
                            VesselId = vessel.Id,
                            Goal = "dispatch evidence",
                            TokenBudget = 2000
                        };

                        ContextPackResponse pack = await service.BuildContextPackAsync(request).ConfigureAwait(false);
                        await service.WarmBaselineCacheAsync(vessel.Id).ConfigureAwait(false);
                        ContextPackResponse? cached = await service.TryGetCachedContextPackAsync(request).ConfigureAwait(false);

                        AssertFalse(Directory.Exists(vesselIndexDirectory), "a context pack must not create an index for a never-indexed vessel");
                        AssertEqual(0, embeddingClient.CallCount, "a context pack on a never-indexed vessel must send nothing to the embedding provider");
                        AssertFalse(pack.Available, "a pack with no code context must say so");
                        AssertEqual(CodeSearchResponse.NotIndexedReason, pack.UnavailableReason);
                        AssertEqual(0, pack.PrestagedFiles.Count, "a pack with no code context stages no file");
                        AssertTrue(pack.Warnings.Any(w => w.StartsWith(CodeSearchResponse.NotIndexedReason, StringComparison.Ordinal)), "the pack records why it has no code context");
                        AssertNull(cached, "a never-indexed vessel has no cached pack");

                        await service.UpdateAsync(vessel.Id).ConfigureAwait(false);
                        ContextPackResponse indexedPack = await service.BuildContextPackAsync(request).ConfigureAwait(false);
                        AssertTrue(indexedPack.Available, "an indexed vessel builds a pack");
                        AssertEqual(1, indexedPack.PrestagedFiles.Count, "an indexed vessel stages its pack");
                        AssertTrue(indexedPack.Results.Count > 0, "an indexed vessel's pack carries search results");
                    }
                }
                finally
                {
                    TryDeleteDirectory(repository.Root);
                    TryDeleteDirectory(dataRoot);
                }
            });
        }

        private static List<CodeIndexRecord> BuildSemanticBlendCorpus(string vesselId)
        {
            return new List<CodeIndexRecord>
            {
                new CodeIndexRecord
                {
                    VesselId = vesselId,
                    Path = "noisy.cs",
                    CommitSha = "abc",
                    ContentHash = "n1",
                    Language = "csharp",
                    StartLine = 1,
                    EndLine = 10,
                    IsReferenceOnly = false,
                    Content = "SearchKeyword SearchKeyword SearchKeyword SearchKeyword SearchKeyword SearchKeyword",
                    EmbeddingVector = new float[] { 0F, 1F, 0F }
                },
                new CodeIndexRecord
                {
                    VesselId = vesselId,
                    Path = "target.cs",
                    CommitSha = "abc",
                    ContentHash = "t1",
                    Language = "csharp",
                    StartLine = 1,
                    EndLine = 3,
                    IsReferenceOnly = false,
                    Content = "conceptual widget",
                    EmbeddingVector = new float[] { 1F, 0F, 0F }
                }
            };
        }

        private static ArmadaSettings BuildSettings(string dataRoot, Action<CodeIndexSettings>? configureCodeIndex)
        {
            CodeIndexSettings codeIndex = new CodeIndexSettings
            {
                IndexDirectory = Path.Combine(dataRoot, "code-index"),
                MaxChunkLines = 20,
                MaxSearchResults = 10,
                MaxContextPackResults = 8,
                UseSemanticSearch = false
            };
            configureCodeIndex?.Invoke(codeIndex);

            ArmadaSettings settings = new ArmadaSettings
            {
                DataDirectory = Path.Combine(dataRoot, "data"),
                ReposDirectory = Path.Combine(dataRoot, "repos"),
                CodeIndex = codeIndex
            };
            settings.InitializeDirectories();
            return settings;
        }

        private static async Task WritePersistedIndexAsync(ArmadaSettings settings, Vessel vessel, IReadOnlyList<CodeIndexRecord> records)
        {
            string indexDir = Path.Combine(settings.CodeIndex.IndexDirectory, vessel.Id);
            Directory.CreateDirectory(indexDir);

            CodeIndexStatus status = new CodeIndexStatus
            {
                VesselId = vessel.Id,
                VesselName = vessel.Name,
                DefaultBranch = vessel.DefaultBranch,
                IndexedCommitSha = "deadbeef",
                CurrentCommitSha = "deadbeef",
                IndexedAtUtc = DateTime.UtcNow,
                Freshness = "Fresh",
                DocumentCount = 1,
                ChunkCount = records.Count,
                IndexDirectory = indexDir,
                LastError = null
            };

            string metadataPath = Path.Combine(indexDir, "metadata.json");
            await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(status, _IndexJsonOptions)).ConfigureAwait(false);

            string chunksPath = Path.Combine(indexDir, "chunks.jsonl");
            using (StreamWriter writer = new StreamWriter(chunksPath))
            {
                foreach (CodeIndexRecord record in records)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(record, _IndexJsonOptions)).ConfigureAwait(false);
                }
            }
        }

        private static CodeIndexService CreateService(
            TestDatabase testDb,
            string dataRoot,
            IEmbeddingClient? embeddingClient = null,
            Action<CodeIndexSettings>? configureCodeIndex = null)
        {
            ArmadaSettings settings = BuildSettings(dataRoot, configureCodeIndex);

            LoggingModule logging = SilentLogging();
            return new CodeIndexService(logging, testDb.Driver, settings, new GitService(logging), embeddingClient, null);
        }

        private static async Task<Vessel> CreateVesselAsync(TestDatabase testDb, string repositoryPath)
        {
            Vessel vessel = new Vessel
            {
                Name = "code-index-vessel-" + Guid.NewGuid().ToString("N"),
                RepoUrl = repositoryPath,
                WorkingDirectory = repositoryPath,
                DefaultBranch = "main"
            };

            return await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
        }

        private static async Task<TestRepository> CreateRepositoryWithFilesAsync(Dictionary<string, string> files)
        {
            string root = NewTempDirectory("armada-code-index-repo-");
            string repo = Path.Combine(root, "repo");
            Directory.CreateDirectory(repo);

            try
            {
                await RunGitAsync(repo, "init", "-b", "main").ConfigureAwait(false);
                await RunGitAsync(repo, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                await RunGitAsync(repo, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                foreach (KeyValuePair<string, string> file in files)
                {
                    string fullPath = Path.Combine(repo, file.Key.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    await File.WriteAllTextAsync(fullPath, file.Value).ConfigureAwait(false);
                }

                await RunGitAsync(repo, "add", ".").ConfigureAwait(false);
                await RunGitAsync(repo, "commit", "-m", "Fixture files").ConfigureAwait(false);
                string commitSha = (await RunGitAsync(repo, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                return new TestRepository(root, repo, commitSha);
            }
            catch
            {
                TryDeleteDirectory(root);
                throw;
            }
        }

        private static async Task AppendCommitAsync(string repoPath, string relativePath, string content, string message)
        {
            string full = Path.Combine(repoPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content).ConfigureAwait(false);
            await RunGitAsync(repoPath, "add", ".").ConfigureAwait(false);
            await RunGitAsync(repoPath, "commit", "-m", message).ConfigureAwait(false);
        }

        private static async Task<List<CodeIndexRecord>> ReadChunkRecordsAsync(CodeIndexStatus status)
        {
            string chunksPath = Path.Combine(status.IndexDirectory, "chunks.jsonl");
            List<CodeIndexRecord> records = new List<CodeIndexRecord>();
            foreach (string line in await File.ReadAllLinesAsync(chunksPath).ConfigureAwait(false))
            {
                if (String.IsNullOrWhiteSpace(line)) continue;
                records.Add(JsonSerializer.Deserialize<CodeIndexRecord>(line, _IndexJsonOptions)!);
            }

            return records;
        }

        private static List<CodeIndexRecord[]> IdenticalCrossFilePairs(List<CodeIndexRecord> records, string firstPath, string secondPath)
        {
            List<CodeIndexRecord[]> pairs = new List<CodeIndexRecord[]>();
            foreach (CodeIndexRecord first in records.Where(r => r.Path == firstPath))
            {
                foreach (CodeIndexRecord second in records.Where(r => r.Path == secondPath))
                {
                    if (String.Equals(first.Content, second.Content, StringComparison.Ordinal))
                        pairs.Add(new[] { first, second });
                }
            }

            return pairs;
        }

        private static double Cosine(float[] a, float[] b)
        {
            double dot = 0;
            double normA = 0;
            double normB = 0;
            for (int i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                normA += a[i] * a[i];
                normB += b[i] * b[i];
            }

            return normA == 0 || normB == 0 ? 0 : dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        }

        private static async Task<TestRepository> CreateRepositoryAsync()
        {
            string root = NewTempDirectory("armada-code-index-repo-");
            string repo = Path.Combine(root, "repo");
            Directory.CreateDirectory(repo);

            try
            {
                await RunGitAsync(repo, "init", "-b", "main").ConfigureAwait(false);
                await RunGitAsync(repo, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                await RunGitAsync(repo, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                Directory.CreateDirectory(Path.Combine(repo, "src"));
                Directory.CreateDirectory(Path.Combine(repo, "docs"));
                Directory.CreateDirectory(Path.Combine(repo, "bin", "Debug"));

                await File.WriteAllTextAsync(
                    Path.Combine(repo, "src", "CodeIndexTarget.cs"),
                    "namespace Sample\n{\n    public class CodeIndexTarget\n    {\n        public string SearchKeyword() => \"dispatch evidence\";\n    }\n}\n").ConfigureAwait(false);

                await File.WriteAllTextAsync(
                    Path.Combine(repo, "docs", "usage.md"),
                    "# Usage\n\nThis document mentions context packs for mission briefs.\n").ConfigureAwait(false);

                await File.WriteAllTextAsync(
                    Path.Combine(repo, ".env"),
                    "SHOULD_NOT_INDEX_SECRET=abc123\n").ConfigureAwait(false);

                await File.WriteAllTextAsync(
                    Path.Combine(repo, "bin", "Debug", "generated.txt"),
                    "SHOULD_NOT_INDEX_BUILD_OUTPUT\n").ConfigureAwait(false);

                await RunGitAsync(repo, "add", ".").ConfigureAwait(false);
                await RunGitAsync(repo, "commit", "-m", "Initial indexed fixture").ConfigureAwait(false);
                string commitSha = (await RunGitAsync(repo, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                return new TestRepository(root, repo, commitSha);
            }
            catch
            {
                TryDeleteDirectory(root);
                throw;
            }
        }

        private static string NewTempDirectory(string prefix)
        {
            string path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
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

        private static LoggingModule SilentLogging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private static async Task<string> RunGitAsync(string workingDirectory, params string[] args)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (string arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using (Process process = new Process { StartInfo = startInfo })
            {
                process.Start();
                string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                await process.WaitForExitAsync().ConfigureAwait(false);

                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException("git failed (exit " + process.ExitCode + "): " + stderr.Trim());
                }

                return stdout;
            }
        }

        /// <summary>
        /// Deterministic bag-of-tokens embedding: identical text gives identical vectors, and text that
        /// shares only part of its tokens gives a lower cosine.
        /// </summary>
        private sealed class TokenHashEmbeddingClient : IEmbeddingClient
        {
            private const int _Dimensions = 256;

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                float[] vector = new float[_Dimensions];
                StringBuilder current = new StringBuilder();
                foreach (char c in (text ?? String.Empty) + " ")
                {
                    if (Char.IsLetterOrDigit(c) || c == '_')
                    {
                        current.Append(c);
                        continue;
                    }

                    if (current.Length > 0)
                    {
                        vector[StableBucket(current.ToString())] += 1F;
                        current.Clear();
                    }
                }

                return Task.FromResult(vector);
            }

            private static int StableBucket(string tokenText)
            {
                uint hash = 2166136261;
                foreach (char c in tokenText)
                {
                    hash ^= c;
                    hash *= 16777619;
                }

                return (int)(hash % _Dimensions);
            }
        }

        private sealed class ConstantVectorEmbeddingClient : IEmbeddingClient
        {
            private readonly float[] _Vector;

            public ConstantVectorEmbeddingClient(float[] vector)
            {
                _Vector = vector ?? throw new ArgumentNullException(nameof(vector));
            }

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                return Task.FromResult(_Vector);
            }
        }

        private sealed class ThrowingEmbeddingClient : IEmbeddingClient
        {
            private readonly Exception _Exception;

            public int CallCount { get; private set; }

            public ThrowingEmbeddingClient(Exception exception)
            {
                _Exception = exception ?? throw new ArgumentNullException(nameof(exception));
            }

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                CallCount++;
                throw _Exception;
            }
        }

        private sealed class SelectiveFailingEmbeddingClient : IEmbeddingClient
        {
            private readonly float[] _Vector;
            private readonly string _FailWhenContains;

            public SelectiveFailingEmbeddingClient(float[] vector, string failWhenContains)
            {
                _Vector = vector ?? throw new ArgumentNullException(nameof(vector));
                _FailWhenContains = failWhenContains ?? throw new ArgumentNullException(nameof(failWhenContains));
            }

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                if ((text ?? String.Empty).Contains(_FailWhenContains, StringComparison.Ordinal))
                    throw new InvalidOperationException("provider rejected the chunk");
                return Task.FromResult(_Vector);
            }
        }

        private sealed class RecordingEmbeddingClient : IEmbeddingClient
        {
            private readonly float[] _Vector;

            public int CallCount { get; private set; }

            public List<string> Inputs { get; } = new List<string>();

            public RecordingEmbeddingClient(float[] vector)
            {
                _Vector = vector ?? throw new ArgumentNullException(nameof(vector));
            }

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                CallCount++;
                Inputs.Add(text ?? string.Empty);
                return Task.FromResult(_Vector);
            }
        }

        private sealed class BatchRecordingEmbeddingClient : IEmbeddingClient
        {
            private readonly float[] _Vector;

            public int BatchCallCount { get; private set; }

            public int SingleCallCount { get; private set; }

            public BatchRecordingEmbeddingClient(float[] vector)
            {
                _Vector = vector ?? throw new ArgumentNullException(nameof(vector));
            }

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                SingleCallCount++;
                return Task.FromResult(_Vector);
            }

            public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken token = default)
            {
                BatchCallCount++;
                IReadOnlyList<float[]> vectors = texts.Select(_ => _Vector).ToList();
                return Task.FromResult(vectors);
            }
        }

        private sealed class TestRepository
        {
            public string Root { get; }

            public string Path { get; }

            public string CommitSha { get; }

            public TestRepository(string root, string path, string commitSha)
            {
                Root = root;
                Path = path;
                CommitSha = commitSha;
            }
        }
    }
}

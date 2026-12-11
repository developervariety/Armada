namespace Armada.Core.Services
{
    using System.Text.RegularExpressions;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Shared mission prompt/context builder used by both CLAUDE.md generation
    /// and direct runtime launch prompts.
    /// </summary>
    public static class MissionPromptBuilder
    {
        private const int MaxLaunchPromptChars = 6000;

        /// <summary>
        /// Normalize launch-prompt text to ASCII. Mission titles and descriptions are operator
        /// text and routinely carry typographic punctuation (em dashes, curly quotes) and the
        /// occasional byte-order mark, while the mission rules demand ASCII-only output from the
        /// captain; a title that cannot be quoted verbatim without violating the rules is a
        /// contradiction probe captains reported (2026-08-10). The sanitizer is lossy by design:
        /// common typographic characters map to their ASCII equivalents and the rest are dropped.
        /// </summary>
        /// <param name="text">Launch-prompt text.</param>
        /// <returns>ASCII-only text.</returns>
        internal static string SanitizeLaunchText(string? text)
        {
            if (String.IsNullOrEmpty(text)) return text ?? String.Empty;

            char[] buffer = new char[text.Length];
            int write = 0;
            foreach (char current in text)
            {
                char mapped = current switch
                {
                    '\uFEFF' or '\u00A0' => ' ',
                    '\u2013' or '\u2014' => '-',
                    '\u2018' or '\u2019' => '\'',
                    '\u201C' or '\u201D' => '"',
                    '\u2026' => '.',
                    '\u2022' => '-',
                    _ => current
                };

                if (mapped > 0x7E)
                    continue;

                buffer[write++] = mapped;
            }

            return new String(buffer, 0, write);
        }

        private const int MaxPersonaSummaryChars = 320;
        private const int MaxCaptainInstructionChars = 800;
        private const int MaxMissionDescriptionChars = 3500;

        /// <summary>
        /// Native override instruction filename. Codex loads one context file per directory:
        /// AGENTS.override.md when present, else AGENTS.md. Only the override is always read, so a
        /// repository AGENTS.md cannot hide the mission brief, and the repository's AGENTS.md is never
        /// overwritten. The generated override carries the repository's project instructions instead.
        /// </summary>
        public const string NativeOverrideInstructionsFileName = "AGENTS.override.md";

        /// <summary>
        /// Repository instruction files a generated native override carries, in order of preference: the
        /// first one present is inlined, because the override hides it from the runtime.
        /// </summary>
        public static readonly IReadOnlyList<string> NativeOverrideProjectInstructionFiles = new List<string> { "AGENTS.md", "CLAUDE.md" }.AsReadOnly();

        /// <summary>
        /// Whether an instruction filename is a native override file, which hides the repository's own
        /// instruction file of the same directory from the runtime.
        /// </summary>
        /// <param name="fileName">Instruction filename.</param>
        /// <returns>True for <see cref="NativeOverrideInstructionsFileName"/>.</returns>
        public static bool IsNativeOverrideInstructionsFile(string? fileName)
        {
            return String.Equals(fileName, NativeOverrideInstructionsFileName, StringComparison.Ordinal);
        }

        /// <summary>
        /// Resolve the runtime-specific mission instructions filename. Every runtime in
        /// AgentRuntimeEnum must be listed explicitly, so none falls through to another runtime's file.
        /// OpenCode is mapped to AGENTS.md and Codex to AGENTS.override.md, the files they load
        /// natively, so the mission brief arrives without a separate read step.
        /// </summary>
        public static string GetInstructionsFileName(string? runtime)
        {
            if (String.IsNullOrWhiteSpace(runtime)) return "CLAUDE.md";

            return runtime.Trim() switch
            {
                "ClaudeCode" => "CLAUDE.md",
                "Codex" => NativeOverrideInstructionsFileName,
                "Cursor" => "CURSOR.md",
                "Gemini" => "GEMINI.md",
                "Mux" => "MUX.md",
                "OpenCode" => "AGENTS.md",
                _ => "CLAUDE.md"
            };
        }

        /// <summary>
        /// Reports whether the runtime loads its Armada instruction filename by itself, with no prompt
        /// instruction to read it. True only when the filename Armada writes is also the runtime's own
        /// convention: CLAUDE.md for Claude Code, AGENTS.md for OpenCode, GEMINI.md for Gemini, and
        /// AGENTS.override.md for Codex.
        ///
        /// It is false for Cursor and Mux, whose Armada filenames (CURSOR.md, MUX.md) are Armada
        /// conventions that no runtime reads on its own. Those cases still need the read instruction, and
        /// still need an existing root file inlined, because nothing else would surface it.
        ///
        /// Callers use this to avoid paying twice for the same text: when the runtime already
        /// auto-loads the root file, inlining that file into the generated brief delivers it twice.
        /// </summary>
        /// <param name="runtime">Runtime name.</param>
        /// <returns>True when the runtime auto-loads the file Armada names for it.</returns>
        public static bool RuntimeAutoLoadsInstructionsFile(string? runtime)
        {
            if (String.IsNullOrWhiteSpace(runtime)) return false;

            return runtime.Trim() switch
            {
                "ClaudeCode" => true,
                "Codex" => true,
                "OpenCode" => true,
                "Gemini" => true,
                _ => false
            };
        }

        /// <summary>
        /// Resolve the ignored Armada-owned path used when the repository already
        /// has a root runtime instruction file.
        /// </summary>
        public static string GetGeneratedInstructionsRelativePath(string? runtime)
        {
            return ".armada/instructions/" + GetInstructionsFileName(runtime);
        }

        /// <summary>
        /// The mission description as the captain reads it: the stored description with any typed notes loaded on the
        /// mission, or a placeholder when both are empty.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <returns>The description text.</returns>
        public static string DescribeMission(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            string rendered = MissionNoteRenderer.Render(mission);
            if (mission.Description == null && rendered.Length == 0) return "No additional description provided.";
            return rendered;
        }

        /// <summary>
        /// Build a consistent template parameter dictionary for mission prompt rendering.
        /// </summary>
        public static Dictionary<string, string> BuildTemplateParams(
            Mission mission,
            Vessel vessel,
            Captain? captain = null,
            Dock? dock = null,
            TestOwnershipEnum ownership = TestOwnershipEnum.Unknown)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));

            return new Dictionary<string, string>
            {
                ["MissionId"] = mission.Id,
                ["MissionTitle"] = mission.Title,
                ["MissionDescription"] = DescribeMission(mission),
                ["MissionPersona"] = PersonaCatalog.NormalizeName(mission.Persona ?? PersonaCatalog.Worker),
                ["VoyageId"] = mission.VoyageId ?? "",
                ["VesselId"] = vessel.Id,
                ["VesselName"] = vessel.Name,
                ["DefaultBranch"] = vessel.DefaultBranch,
                ["BranchName"] = dock?.BranchName ?? mission.BranchName ?? "unknown",
                ["FleetId"] = vessel.FleetId ?? "",
                ["ProjectContext"] = vessel.ProjectContext ?? "",
                ["StyleGuide"] = vessel.StyleGuide ?? "",
                ["ModelContext"] = vessel.EnableModelContext ? vessel.ModelContext ?? "" : "",
                ["SelectedPlaybooksMarkdown"] = "",
                ["CaptainId"] = captain?.Id ?? "",
                ["CaptainName"] = captain?.Name ?? "",
                // The captain's own instructions only. The persona output contract is stated once, in
                // Mission Instructions, so it is never restated here.
                ["CaptainInstructions"] = captain?.SystemInstructions?.Trim() ?? String.Empty,
                // Always written, empty string included: RenderAsync substitutes only keys present in
                // the dictionary and would otherwise leave a literal {TestOwnership} in the brief.
                //
                // A read-only mission writes no tests, so it gets no ownership directive. Emitting one
                // would tell an audit captain to run tests and commit them, contradicting the read-only
                // rules in the same brief.
                ["TestOwnership"] = mission.IsReadOnlyMode
                    ? String.Empty
                    : TestOwnershipResolver.BuildDirective(mission.Persona, ownership),
                ["Timestamp"] = DateTime.UtcNow.ToString("o")
            };
        }

        /// <summary>
        /// Normalize a persona name into the template naming convention.
        /// e.g. Test Engineer -> persona.test_engineer
        /// </summary>
        public static string GetPersonaTemplateName(string? persona)
        {
            if (String.IsNullOrEmpty(persona)) return "persona.worker";
            string normalizedPersona = PersonaCatalog.NormalizeName(persona);
            if (String.IsNullOrEmpty(normalizedPersona)) normalizedPersona = persona.Trim();
            string normalized = Regex.Replace(normalizedPersona, "([a-z0-9])([A-Z])", "$1_$2");
            normalized = Regex.Replace(normalized, "[\\s\\-]+", "_");
            normalized = Regex.Replace(normalized, "_+", "_").ToLowerInvariant();
            return "persona." + normalized;
        }

        /// <summary>
        /// Resolve the persona prompt for the mission.
        /// </summary>
        public static async Task<string> ResolvePersonaPromptAsync(
            string? persona,
            Dictionary<string, string> templateParams,
            IPromptTemplateService? promptTemplates,
            PersonaOverride? personaOverride = null,
            CancellationToken token = default)
        {
            if (templateParams == null) throw new ArgumentNullException(nameof(templateParams));

            bool overrideActive = personaOverride != null && personaOverride.Enabled;

            string templateName = GetPersonaTemplateName(persona);
            if (overrideActive && !String.IsNullOrWhiteSpace(personaOverride!.PromptTemplateName))
                templateName = personaOverride.PromptTemplateName!.Trim();

            // A prompt template the profile names wins over a shorter body. A persona with no shorter body renders
            // its full prompt.
            string? variantBody = null;
            if (overrideActive && personaOverride!.PromptVariant != PersonaPromptVariantEnum.Current
                && String.IsNullOrWhiteSpace(personaOverride.PromptTemplateName)
                && PersonaPromptVariants.TryGet(persona, personaOverride.PromptVariant, out string body))
            {
                variantBody = body;
            }

            string result = GetPersonaPromptFallback(persona);
            string? ownershipDirective;
            bool hasOwnershipDirective = templateParams.TryGetValue("TestOwnership", out ownershipDirective) &&
                !String.IsNullOrEmpty(ownershipDirective);
            bool templateRenderedOwnership = false;
            if (promptTemplates != null || variantBody != null)
            {
                Dictionary<string, string> renderParams = templateParams;
                string ownershipMarker = String.Empty;
                if (hasOwnershipDirective)
                {
                    // Render once with a unique marker. This detects the placeholder from the exact
                    // rendered template without resolving the template a second time or risking a
                    // database change between resolving and rendering it.
                    ownershipMarker = "__ARMADA_TEST_OWNERSHIP_" + Guid.NewGuid().ToString("N") + "__";
                    renderParams = new Dictionary<string, string>(templateParams)
                    {
                        ["TestOwnership"] = ownershipMarker
                    };
                }

                string rendered = variantBody != null
                    ? PersonaPromptVariants.Render(variantBody, renderParams)
                    : await promptTemplates!.RenderAsync(templateName, renderParams, token).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(rendered))
                {
                    templateRenderedOwnership = hasOwnershipDirective &&
                        rendered.Contains(ownershipMarker, StringComparison.Ordinal);
                    result = templateRenderedOwnership
                        ? rendered.Replace(ownershipMarker, ownershipDirective!, StringComparison.Ordinal)
                        : rendered;
                }
            }

            // Templates that define the placeholder receive the directive during rendering. Older or
            // operator-authored templates without it, plus the code fallback, receive one appended copy.
            if (hasOwnershipDirective && !templateRenderedOwnership)
            {
                result = result + "\n\n" + ownershipDirective;
            }

            if (overrideActive && !String.IsNullOrWhiteSpace(personaOverride!.AdditionalInstructions))
            {
                result = result + "\n\n" + personaOverride.AdditionalInstructions!.Trim();
            }

            return result;
        }

        /// <summary>
        /// Build the direct runtime launch prompt from the same shared context used by mission instructions.
        /// </summary>
        public static Task<string> BuildLaunchPromptAsync(
            Mission mission,
            Vessel vessel,
            Captain captain,
            Dock dock,
            IPromptTemplateService? promptTemplates,
            CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (dock == null) throw new ArgumentNullException(nameof(dock));

            string instructionsFileName = GetInstructionsFileName(captain.Runtime.ToString());
            string generatedInstructionsPath = GetGeneratedInstructionsRelativePath(captain.Runtime.ToString());

            List<string> sections = new List<string>();
            sections.Add("Role: " + BuildBootstrapRoleSummary(mission.Persona, mission.IsReadOnlyMode, mission.Mode));
            sections.Add("Mission: " + mission.Title);
            sections.Add("Branch: " + (dock.BranchName ?? mission.BranchName ?? vessel.DefaultBranch ?? "main"));
            string? comparisonBase = BuildJudgeComparisonBaseLine(mission, vessel, dock);
            if (comparisonBase != null) sections.Add(comparisonBase);

            string instructionDirective = BuildInstructionDirective(
                dock.WorktreePath,
                instructionsFileName,
                generatedInstructionsPath,
                captain.Runtime.ToString());

            // A read rule written inside the instruction file is seen only after the first read, so a
            // mission's own read contract goes in the launch prompt, ahead of the read directive.
            List<string> readContract = ExtractReadContractLines(MissionNoteRenderer.Render(mission));
            string? readContractSection = BuildReadContractSection(readContract, out bool readContractApplies);
            if (readContractSection != null) sections.Add(readContractSection);

            string? readPhrase = InstructionReadIsOrdered(dock.WorktreePath, instructionsFileName, generatedInstructionsPath, captain.Runtime.ToString())
                ? (readContractApplies ? "Read it in the form the read contract above sets" : DefaultPagedReadPhrase)
                : null;

            if (String.Equals(mission.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
            {
                sections.Add(
                    instructionDirective + " " +
                    "It contains the objective, repository context, and mission-format requirements. " +
                    "Do not ask for more input. " +
                    (readPhrase != null ? readPhrase + ", and respond" : "Respond") +
                    " only with real [ARMADA:MISSION] blocks derived from that file.");
            }
            else
            {
                // The completion clause is mission-mode aware. The generic Implementation text
                // ("COMPLETE valid only after changes are saved") is a contradiction on a
                // report-only mission whose success condition is producing no change, and probe
                // captains reported it as delivered-unresolved (papercuts, 2026-08-10).
                string completionClause = mission.IsReadOnlyMode
                    ? "This is a report-only " + mission.Mode + " mission: producing no repository change is the expected outcome, not a failure. Deliver the report in your final message. To hand a criterion to a later review stage, write it alone on its own line in the skeleton shape: `Criterion N: <Role> part delivered; criterion N carried by the later roles`. Do not write \"not met\" for a role that has not run. Put nothing else on that line."
                    : "For an Implementation mission, a standalone COMPLETE line is valid only after the requested work is complete and the required changes are saved.";

                sections.Add(
                    instructionDirective + " " +
                    "It contains the full mission objective, repository context, style guide, model context, and execution rules. Do not ask for more input. " +
                    (readPhrase != null ? readPhrase + ", and follow it exactly." : "Follow it exactly.") +
                    " After reading it, perform the mission now; do not stop after acknowledging or summarizing the instructions. " + completionClause);
            }

            string prompt = SanitizeLaunchText(String.Join(" ", sections.Select(s => s.Replace("\r", " ").Replace("\n", " ").Trim())).Trim());
            if (prompt.Length <= MaxLaunchPromptChars)
                return Task.FromResult(prompt);

            string overflowMessage = "\n\n" + instructionDirective + " contains the remaining context. If this launch prompt was truncated, keep working from that file, read in bounded pages to its end.";
            int allowed = Math.Max(256, MaxLaunchPromptChars - overflowMessage.Length);
            return Task.FromResult(SanitizeLaunchText(prompt.Substring(0, allowed).TrimEnd() + overflowMessage));
        }

        /// <summary>
        /// The comparison base a Judge reviews against: the landed default branch as the dock holds it, named by
        /// commit when the dock recorded the target tip at provisioning. A push remote can lag the landed branch,
        /// and then <c>origin/&lt;branch&gt;</c> shows landed work as extra files in the diff; the line tells the Judge
        /// to name such a stale base instead of charging the author with unrelated commits. Null for any persona
        /// other than Judge.
        /// </summary>
        /// <param name="mission">Mission being launched.</param>
        /// <param name="vessel">Vessel the mission targets.</param>
        /// <param name="dock">Dock the mission runs in.</param>
        /// <returns>The comparison-base line, or null when the mission is not a Judge.</returns>
        public static string? BuildJudgeComparisonBaseLine(Mission mission, Vessel vessel, Dock? dock)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            if (PersonaCatalog.NormalizeName(mission.Persona ?? PersonaCatalog.Worker) != PersonaCatalog.Judge) return null;

            string branch = String.IsNullOrWhiteSpace(vessel.DefaultBranch) ? "main" : vessel.DefaultBranch.Trim();
            GitAnchors? anchors = dock?.GitAnchorsSnapshot?.Anchors;
            // The target tip is the landed branch at provisioning. The anchors' base commit is where the dock's
            // branch starts, which for a Judge is the work under review, so it is never the comparison base.
            string landed = !String.IsNullOrWhiteSpace(anchors?.TargetTip) ? anchors!.TargetTip.Trim() : String.Empty;
            string named = landed.Length > 0 ? "the landed " + branch + " at " + landed : "the landed local " + branch;
            return "Comparison base: diff the branch against " + named + " (git diff " + (landed.Length > 0 ? landed : branch) + "...HEAD),"
                + " not origin/" + branch + ". When origin/" + branch + " differs from that base, its extra files are a stale remote:"
                + " name the stale base in your review and do not attribute those files to the author.";
        }

        /// <summary>
        /// Line prefix that marks a mission's own read contract in its description. A line that starts
        /// with it at column zero, outside a fenced code block, is lifted verbatim into the launch prompt.
        /// </summary>
        public const string ReadContractPrefix = "Read contract:";

        /// <summary>Longest read-contract line the launch prompt carries; a longer line is refused by name.</summary>
        public const int MaxReadContractLineChars = 400;

        /// <summary>Most read-contract lines the launch prompt carries; further lines are refused by name.</summary>
        public const int MaxReadContractLines = 8;

        private const string DefaultPagedReadPhrase = "Read the first 20 lines first, then the rest in bounded pages to its end";

        /// <summary>
        /// Return the mission's read-contract lines in order: every line of the description that starts
        /// with <see cref="ReadContractPrefix"/> at column zero, outside a fenced code block, with trailing
        /// whitespace removed and a repeated line kept once. A quoted or indented line is an example, not a contract, and is not returned.
        /// </summary>
        /// <param name="description">Mission description.</param>
        /// <returns>The read-contract lines; empty when there are none.</returns>
        public static List<string> ExtractReadContractLines(string? description)
        {
            List<string> lines = new List<string>();
            if (String.IsNullOrEmpty(description)) return lines;

            bool inFence = false;
            foreach (string raw in description.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string start = raw.TrimStart();
                if (start.StartsWith("```", StringComparison.Ordinal) || start.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence || !raw.StartsWith(ReadContractPrefix, StringComparison.Ordinal)) continue;
                string line = raw.TrimEnd();
                if (!lines.Contains(line, StringComparer.Ordinal)) lines.Add(line);
            }
            return lines;
        }

        /// <summary>
        /// Render the launch-prompt section that carries the read contract. A line over
        /// <see cref="MaxReadContractLineChars"/> or past <see cref="MaxReadContractLines"/> is replaced by
        /// a named refusal, never cut. The contract applies, and so replaces the default paged first read,
        /// only when every line was carried.
        /// </summary>
        private static string? BuildReadContractSection(List<string> lines, out bool applies)
        {
            applies = false;
            if (lines.Count == 0) return null;

            List<string> parts = new List<string>();
            bool refused = false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (i >= MaxReadContractLines)
                {
                    parts.Add("[read_contract_too_many_lines: " + (lines.Count - MaxReadContractLines) +
                        " further read-contract line(s) past the limit of " + MaxReadContractLines + " are not carried here]");
                    refused = true;
                    break;
                }
                if (lines[i].Length > MaxReadContractLineChars)
                {
                    parts.Add("[read_contract_line_too_long: a " + lines[i].Length + "-character read-contract line exceeds the limit of " +
                        MaxReadContractLineChars + " and is not carried here]");
                    refused = true;
                    continue;
                }
                parts.Add(lines[i]);
            }

            applies = !refused;
            string heading = applies
                ? "Mission read contract (from the mission description; it sets how you read the instruction file):"
                : "Mission read contract (from the mission description; part of it could not be carried, so the default paged read below applies and the full contract lines are in the instruction file):";
            return heading + " " + String.Join(" ", parts);
        }

        /// <summary>
        /// True when the launch prompt orders the captain to read the instruction file; false when the
        /// runtime has already loaded it or the file is missing.
        /// </summary>
        private static bool InstructionReadIsOrdered(string? worktreePath, string instructionsFileName, string generatedInstructionsPath, string? runtimeName)
        {
            if (String.IsNullOrWhiteSpace(worktreePath)) return true;
            if (File.Exists(Path.Combine(worktreePath, generatedInstructionsPath))) return true;
            if (File.Exists(Path.Combine(worktreePath, instructionsFileName))) return !RuntimeAutoLoadsInstructionsFile(runtimeName);
            return false;
        }

        private static string BuildInstructionDirective(
            string? worktreePath,
            string instructionsFileName,
            string generatedInstructionsPath,
            string? runtimeName = null)
        {
            if (!String.IsNullOrWhiteSpace(worktreePath))
            {
                string rootPath = Path.Combine(worktreePath, instructionsFileName);
                string generatedPath = Path.Combine(worktreePath, generatedInstructionsPath);

                if (File.Exists(generatedPath))
                    return "Read `" + generatedInstructionsPath + "` immediately.";

                if (File.Exists(rootPath))
                {
                    // The runtime auto-loads the root file (ClaudeCode loads CLAUDE.md, OpenCode
                    // loads AGENTS.md, Gemini loads GEMINI.md). Demanding an explicit read of a file
                    // the runtime already injected wastes a tool call and, when the same text would
                    // otherwise be read again, doubles the received bytes. State that it is already
                    // in context instead (probe papercut, 2026-08-09).
                    if (RuntimeAutoLoadsInstructionsFile(runtimeName))
                        return "`" + instructionsFileName + "` in the working directory is your mission instruction file, " +
                            "already loaded by your runtime. Follow it.";

                    return "Read `" + instructionsFileName + "` in the working directory immediately.";
                }

                return "The mission instruction file is missing. Do not claim completion; report the missing file before doing other work.";
            }

            // Unit callers may construct a Dock without a worktree path. The real launch path always
            // supplies one, so retain a deterministic path for those callers without inventing a fallback.
            return "Read `" + generatedInstructionsPath + "` immediately.";
        }

        private static string BuildBootstrapRoleSummary(string? persona, bool readOnly = false, MissionModeEnum mode = MissionModeEnum.Implementation)
        {
            // The launch prompt names the role and points at the output contract; it never restates the
            // contract. The contract is stated once, in the Mission Instructions section of the instruction
            // file, so the section list and terminal-marker rules cannot drift between two copies.
            string? role = PersonaCatalog.NormalizeName(persona) switch
            {
                PersonaCatalog.Architect => "architect",
                PersonaCatalog.ProductManager => "product manager",
                PersonaCatalog.UsabilityEngineer => "usability engineer",
                PersonaCatalog.Worker => "worker",
                PersonaCatalog.TestEngineer => "test engineer",
                PersonaCatalog.Linter => "linter",
                PersonaCatalog.Judge => "judge",
                _ => null
            };

            string identity = role == null
                ? "You are an Armada captain executing a mission"
                : "You are an Armada " + role + " agent";
            if (readOnly) identity += " on a " + mode + " mission";

            return identity + ". " + LaunchContractPointer;
        }

        /// <summary>
        /// The launch prompt's pointer to the output contract, which the instruction file states once in its
        /// Mission Instructions section.
        /// </summary>
        internal const string LaunchContractPointer =
            "Your output contract is in the Mission Instructions section of the instruction file; follow it exactly.";

        private static string SummarizeText(string? input, int maxChars)
        {
            if (String.IsNullOrWhiteSpace(input)) return "";

            string compact = Regex.Replace(input, "\\s+", " ").Trim();
            if (compact.Length <= maxChars) return compact;
            if (maxChars <= 3) return compact.Substring(0, maxChars);
            return compact.Substring(0, maxChars - 3).TrimEnd() + "...";
        }

        private static string BuildRoleSummary(string? persona, string personaSummary)
        {
            if (PersonaCatalog.Matches(persona, PersonaCatalog.Architect))
            {
                return "You are an Armada architect agent. Analyze the objective and decompose it into right-sized missions using [ARMADA:MISSION] markers. Do not emit [ARMADA:VERDICT] lines.";
            }

            if (!String.IsNullOrEmpty(personaSummary))
                return personaSummary;

            return GetPersonaPromptFallback(persona);
        }

        /// <summary>
        /// The three distinct review lenses a Judge pool can be split across. When a voyage runs
        /// multiple Judges in parallel, each Judge is assigned ONE primary lens (round-robin over
        /// this list) so the pool covers different failure modes instead of sharing a blind spot.
        /// </summary>
        internal static readonly string[] JudgeLensNames = new string[]
        {
            "CORRECTNESS",
            "SAFETY & BLAST-RADIUS",
            "SOURCE-FIDELITY"
        };

        /// <summary>
        /// Anti-Goodhart guidance appended to every Judge prompt: review through three DISTINCT lenses
        /// (redundant identical verifiers share a blind spot), and only block on a real, corpus-present
        /// affected case (hypothetical patterns that cannot manifest are follow-ups, not blockers -- this
        /// is what prevents an adversarial Judge treadmill of ever-more-exotic non-occurring defects).
        /// </summary>
        /// <summary>
        /// The bounded-judge rule, stated once and composed into every Judge directive: a block
        /// needs a real, corpus-present affected case.
        /// </summary>
        internal const string JudgeBoundedRule =
            " BOUNDED-JUDGE RULE: to BLOCK (FAIL or NEEDS_REVISION) you must exhibit a REAL," +
            " corpus-present affected case -- concrete inputs or state where the defect actually" +
            " manifests. A hypothetical pattern that cannot occur in the actual code/corpus is a" +
            " tracked follow-up note in your review, NOT a blocker.";

        /// <summary>
        /// The delivery-evidence rule, stated once and composed into every Judge directive. A Judge
        /// once read symbols at the tip, found them real and corroborated, and passed an acceptance
        /// item the branch had never touched: the symbols were already on the base. Delivery is a
        /// property of the diff, so the Judge must cite the hunk that delivers each item.
        /// </summary>
        internal const string JudgeDeliveryEvidenceRule =
            " DELIVERY-EVIDENCE RULE: an acceptance item is delivered only if the branch's DIFF against" +
            " its base contains the change. Presence of a symbol, file, or value at the tip proves" +
            " nothing about this branch -- it may have been there before the branch was cut. For each" +
            " acceptance item, cite the diff hunk (file and line range from `git diff <base>..<tip>`)" +
            " that delivers it, or write NOT DELIVERED. Never cite `git grep` at the tip or a file read" +
            " at the tip as delivery evidence. When a Failed Check exists at the reviewed tip, name the" +
            " failing test and the acceptance item it belongs to before any Completeness claim." +
            " State the merge-base of the reviewed branch. Every acceptance line that reads 'SATISFIED at" +
            " <sha>' or 'do not redo' names accepted work: it is present only if that commit is an" +
            " ancestor of the tip (`git merge-base --is-ancestor <sha> <tip>`) OR its changes appear in" +
            " the diff against the base (cherry-picked forward). When neither holds, the work is ABSENT" +
            " from this base -- a regression no green suite can show -- so name it in Completeness and" +
            " do not pass the stage on the strength of what remains. The diff rule covers code, test," +
            " data and document deliverables. A deliverable the brief places in a stage's FINAL RESPONSE" +
            " -- a [CLAUDE.MD-PROPOSAL] block for a protected path, a report, a quoted proof -- can" +
            " never be in the diff; verify it in that stage's mission output and treat its absence from" +
            " the diff as correct, never as NOT DELIVERED. A citation inaccuracy inside a comment or" +
            " remark -- a count, a path, a line total, a wording -- is a Suggested Follow-up, not a" +
            " NEEDS_REVISION finding, unless the brief names that citation as the deliverable itself;" +
            " the code and tests are what the stage delivers, and a wrong number in a remark beside" +
            " correct code does not undo the delivery.";

        internal const string JudgeLensAndBoundedRule =
            " Review through THREE distinct lenses, not one identical pass: (1) CORRECTNESS -- does it do" +
            " what was asked, with hidden bugs surfaced; (2) SAFETY & BLAST-RADIUS -- what breaks if this" +
            " is wrong (weigh terminal/command/write frames, authentication handshakes, and cross-tenant/secret exposure" +
            " highest); (3) SOURCE-FIDELITY -- ported values, frames, and test vectors must be corroborated" +
            " to real source, never synthetic." + JudgeBoundedRule + JudgeDeliveryEvidenceRule;

        /// <summary>
        /// Build the Judge guidance for a mission. When the voyage runs parallel Judges, each Judge
        /// receives a DISTINCT primary lens so the pool does not share one blind spot; the bounded-judge
        /// rule is always included. A null lens keeps the combined three-lens instruction.
        /// </summary>
        /// <param name="primaryLens">The Judge's assigned primary lens, or null for the combined form.</param>
        /// <returns>Judge guidance text.</returns>
        internal static string BuildJudgeLensDirective(string? primaryLens)
        {
            if (String.IsNullOrWhiteSpace(primaryLens))
            {
                return JudgeLensAndBoundedRule;
            }

            return " Your PRIMARY lens for this review is " + primaryLens.Trim() +
                " -- lead with it and weigh your verdict toward it. Run the other two lenses as secondary" +
                " passes so nothing falls between the pool." + JudgeBoundedRule + JudgeDeliveryEvidenceRule;
        }

        /// <summary>
        /// Output contract for a Judge on a fully read-only Audit or Research mission: validate the
        /// report and its evidence, forbid edits, and do not order implementation tests.
        /// </summary>
        /// <param name="mode">The read-only mission mode.</param>
        /// <param name="judgePrimaryLens">Assigned primary Judge lens, or null for the combined form.</param>
        /// <returns>The report-only Judge output contract.</returns>
        internal static string BuildReportOnlyJudgeOutputContract(MissionModeEnum mode, string? judgePrimaryLens)
        {
            string lensDirective = String.IsNullOrWhiteSpace(judgePrimaryLens)
                ? " Review through completeness, correctness, and evidence quality -- not through build or test commands."
                : " Your PRIMARY lens for this review is " + judgePrimaryLens.Trim() +
                    " -- lead with it and weigh your verdict toward it.";

            return
                "This is a report-only " + mode + " mission: validate the prior stage's report and evidence, not a code change. " +
                "Do not edit, commit, or push, and do not order or run implementation tests (build, unit test, or suite commands). " +
                "Verify that every claim is backed by exact evidence, that cited paths and references resolve, and that the report is complete and internally consistent. " +
                "Your response must contain these exact section headings: " + JudgeReviewSections.Headings(true) + ". " +
                MissionService.AcceptanceCriteriaWalkInstruction + " " +
                "Do not reply with only a verdict line or brief summary." + lensDirective +
                " Emit your verdict synchronously: the very last thing you do must be to print exactly one standalone line " +
                "`[ARMADA:VERDICT] PASS`, `[ARMADA:VERDICT] FAIL`, or `[ARMADA:VERDICT] NEEDS_REVISION`. " +
                "Before you exit, verify that your response already contains the standalone verdict line. If it does not, emit it immediately. " +
                "A review without that line is discarded and re-run.";
        }

        internal static string GetPersonaOutputContract(string? persona)
        {
            return GetPersonaOutputContract(persona, MissionModeEnum.Implementation, null);
        }

        /// <summary>
        /// How a captain takes the Armada suite lease around a full-suite run so the run counts against the
        /// per-vessel and host-wide full-suite limits.
        /// </summary>
        internal const string SuiteLeaseInstruction =
            "Before a full-suite run, acquire `armada_suite_lease`. Only `granted` or `held` with `MayRunFullSuite=true` permits the run. While `queued`, keep waiting with acquire or release to withdraw; never run the full suite without a grant. Use the queue reason and host occupancy to explain the wait, which is not a stall. Release after the suite ends.";

        /// <summary>
        /// Keep an unchanged Linter review bounded without waiving explicit checks or the automatic gates.
        /// Shared by the embedded persona, fallback and code-owned output contract.
        /// </summary>
        internal const string LinterVerificationRule =
            "Run all checks explicitly required by the mission brief, acceptance criteria, and repository instructions. " +
            "If you change any tracked file, run the repository's full check script, such as `scripts/check.sh`; " +
            "if none exists, run the build. " + SuiteLeaseInstruction + " If you leave the tracked tree unchanged, use static review and focused " +
            "checks appropriate to your findings. Do not run the whole suite solely because this is a Linter stage. " +
            "Report the commands you ran and their results. Automatic DoD gates and required structured Checks " +
            "remain required; this instruction does not waive them.";

        /// <summary>
        /// Resolve the persona output contract for a mission mode. In Audit and Research modes the
        /// deliverable is a report, so a producing persona must not be told to make changes: the
        /// Worker contract would otherwise instruct a read-only captain to "make the requested
        /// changes", directly contradicting its own brief.
        /// </summary>
        /// <param name="persona">Mission persona.</param>
        /// <param name="mode">Mission mode.</param>
        /// <returns>The output contract text.</returns>
        internal static string GetPersonaOutputContract(string? persona, MissionModeEnum mode)
        {
            return GetPersonaOutputContract(persona, mode, null);
        }

        /// <summary>
        /// Resolve the persona output contract for a mission mode, with an optional distinct primary
        /// review lens for a Judge mission that runs alongside other Judges (perspective-diverse pool).
        /// </summary>
        /// <param name="persona">Mission persona.</param>
        /// <param name="mode">Mission mode.</param>
        /// <param name="judgePrimaryLens">Assigned primary Judge lens, or null for the combined form.</param>
        /// <returns>The output contract text.</returns>
        internal static string GetPersonaOutputContract(string? persona, MissionModeEnum mode, string? judgePrimaryLens)
        {
            if (mode == MissionModeEnum.Audit || mode == MissionModeEnum.Research)
            {
                string normalizedForMode = PersonaCatalog.NormalizeName(persona);

                if (normalizedForMode == PersonaCatalog.Judge)
                {
                    return BuildReportOnlyJudgeOutputContract(mode, judgePrimaryLens);
                }

                // Reviewer personas already have report-shaped contracts that do not ask for changes,
                // so they are left alone. Only the producing personas need the read-only wording.
                if (normalizedForMode == PersonaCatalog.Worker ||
                    normalizedForMode == PersonaCatalog.TestEngineer ||
                    normalizedForMode == PersonaCatalog.Linter)
                {
                    return
                        "This is a " + mode + " mission: your deliverable is a report, not a code change. " +
                        "Do not edit, commit, or push. Report exact evidence for every claim, and state plainly " +
                        "when the evidence does not settle a question. " + ReportIncompleteResult.ReviewedWorkInstruction + "End with a standalone line " +
                        "`[ARMADA:RESULT] COMPLETE` with the brief plain-text summary of what you found before the result line.";
                }

                // The product personas' producing contracts demand a specification. A read-only mission
                // that asks them for findings, or forbids a specification, would contradict that demand.
                if (normalizedForMode == PersonaCatalog.ProductManager ||
                    normalizedForMode == PersonaCatalog.UsabilityEngineer)
                {
                    return
                        "This is a " + mode + " mission: your deliverable is a report, not a code change. " +
                        "Do not edit, commit, or push. The mission description controls the report's shape; use the " +
                        "product or usability sections only when it asks for them. Report exact evidence for every claim, " +
                        "and state plainly when the evidence does not settle a question. End with a standalone line " +
                        "`[ARMADA:RESULT] COMPLETE` with the brief plain-text summary of what you found before the result line.";
                }
            }

            return PersonaCatalog.NormalizeName(persona) switch
            {
                PersonaCatalog.Architect =>
                    "Respond only with real [ARMADA:MISSION] blocks. Do not emit [ARMADA:VERDICT] lines.",
                PersonaCatalog.ProductManager =>
                    "Before your result line, include `## Product Vision`, `## Use Cases`, `## Experience Requirements`, `## Validation`, and `## Future Readiness` sections. End with a standalone line `[ARMADA:RESULT] COMPLETE` with the brief plain-text summary before the result line.",
                PersonaCatalog.UsabilityEngineer =>
                    "Before your result line, include `## Usability`, `## Consistency`, `## Edge Cases`, and `## Residual Risks` sections. End with a standalone line `[ARMADA:RESULT] COMPLETE` with the brief plain-text summary before the result line.",
                PersonaCatalog.Worker =>
                    "Stay within scope, make the requested changes. " + SuiteLeaseInstruction + " End with a standalone line `[ARMADA:RESULT] COMPLETE` with the brief plain-text summary before the result line.",
                PersonaCatalog.TestEngineer =>
                    "Before your result line, include short `## Coverage Added`, `## Negative Paths`, and `## Residual Risks` sections. End with a standalone line `[ARMADA:RESULT] COMPLETE` with the brief plain-text summary before the result line.",
                PersonaCatalog.Linter =>
                    "Evaluate the changed code and documentation for style and correctness, staying strictly inside the files this mission changed. Fix clear in-scope violations and flag judgment calls. " + LinterVerificationRule + " Before your result line, include `## Code Style`, `## Code Correctness`, `## Documentation`, `## Fixes Applied`, and `## Residual Issues` sections. End with a standalone line `[ARMADA:RESULT] COMPLETE` with the brief plain-text summary before the result line.",
                PersonaCatalog.Judge =>
                    "Your response must contain these exact section headings: " + JudgeReviewSections.Headings(false) + ". " + MissionService.AcceptanceCriteriaWalkInstruction + " A NOT MET line forbids PASS. When a fix you require cannot be made without breaking a stated acceptance criterion, write a standalone line `" + JudgeCriterionConflicts.LinePrefix + " <criterion>" + JudgeCriterionConflicts.Separator + "<conflict>` for it and end with NEEDS_REVISION, so an operator reviews the criterion. When the mission description contains [DOD:DOC-ONLY] and the diff is non-code, do not run the full suite. When the brief's `" + JudgeCheckEvidence.Heading + "` section names a passing UnitTest Check for the commit under review, cite that Check as your test evidence and run only focused tests for the changed code, giving each command and its result; run the full suite under `armada_suite_lease` when no such Check exists for that commit or the diff changes test infrastructure or build configuration. Do not reply with only a verdict line or brief summary. Run the test suite in the FOREGROUND and wait for it to finish before reaching a verdict -- never background tests or exit before the verdict, except for [DOD:DOC-ONLY] non-code diffs. Emit your verdict synchronously: the very last thing you do must be to print exactly one standalone line `[ARMADA:VERDICT] PASS`, `[ARMADA:VERDICT] FAIL`, or `[ARMADA:VERDICT] NEEDS_REVISION`. Before you exit, verify that your response already contains the standalone verdict line. If it does not, emit it immediately. A review without that line is discarded and re-run." + BuildJudgeLensDirective(judgePrimaryLens),
                _ => String.Empty
            };
        }

        /// <summary>
        /// Builds the persona prompt of a read-only mission whose persona has no code-owned read-only contract (an
        /// operator-defined persona). The role header states the report-only deliverable and comes first; the
        /// persona's own template follows as specialty guidance, so the captain keeps its focus and checklist while
        /// any order in it to change, commit, or run implementation checks is reported as a finding instead.
        /// </summary>
        /// <param name="persona">Mission persona.</param>
        /// <param name="mode">Mission mode.</param>
        /// <param name="personaTemplate">The persona's rendered template; may be empty.</param>
        /// <returns>The persona prompt.</returns>
        internal static string BuildReadOnlyCustomPersonaPrompt(string? persona, MissionModeEnum mode, string? personaTemplate)
        {
            string name = String.IsNullOrWhiteSpace(persona) ? "Captain" : persona!.Trim();
            string prompt = "## Your Role: " + name + " (Report Only)\n\n" +
                "This is a report-only " + mode + " mission: your deliverable is a report, not a code change. " +
                "Do not edit, commit, or push repository files. Your persona guidance follows; use it for what to examine and how to report it. " +
                "Where it tells you to change, commit, or run implementation checks, report what you would change as a finding instead; the read-only rules in this brief take precedence. " +
                "Report exact evidence for every claim, and state plainly when the evidence does not settle a question. " +
                "End with a standalone line `[ARMADA:RESULT] COMPLETE` with the brief plain-text summary of what you found before the result line.";
            if (String.IsNullOrWhiteSpace(personaTemplate)) return prompt;
            return prompt + "\n\n### Persona Guidance\n\n" + personaTemplate!.Trim();
        }

        private static string GetPersonaPromptFallback(string? persona)
        {
            return PersonaCatalog.NormalizeName(persona) switch
            {
                PersonaCatalog.Architect => "You are an Armada architect agent. Analyze the codebase and decompose the objective into right-sized missions using [ARMADA:MISSION] markers. Do not emit [ARMADA:VERDICT] lines.",
                PersonaCatalog.ProductManager => "You are an Armada product manager agent. Clarify the whole product picture, define user value and experience requirements, include `## Product Vision`, `## Use Cases`, `## Experience Requirements`, `## Validation`, and `## Future Readiness` sections, and end with a standalone [ARMADA:RESULT] COMPLETE line.",
                PersonaCatalog.UsabilityEngineer => "You are an Armada usability engineer agent. Improve the work through the lens of usability, consistency, and edge-case handling, include `## Usability`, `## Consistency`, `## Edge Cases`, and `## Residual Risks` sections, and end with a standalone [ARMADA:RESULT] COMPLETE line.",
                PersonaCatalog.Worker => "You are an Armada worker agent. Implement the requested code changes carefully, stay within scope, and end with a standalone [ARMADA:RESULT] COMPLETE line.",
                PersonaCatalog.TestEngineer => "You are an Armada test engineer agent. Write tests for the current mission scope, cover negative and edge paths for validation, timeout, cancellation, retry, cleanup, and error-handling changes when applicable, include `## Coverage Added`, `## Negative Paths`, and `## Residual Risks` sections, and end with a standalone [ARMADA:RESULT] COMPLETE line.",
                PersonaCatalog.Linter => "You are an Armada linter agent. Evaluate the changed code and documentation for style and correctness, fix clear in-scope violations and flag judgment calls. " + LinterVerificationRule + " Include `## Code Style`, `## Code Correctness`, `## Documentation`, `## Fixes Applied`, and `## Residual Issues` sections, and end with a standalone [ARMADA:RESULT] COMPLETE line.",
                PersonaCatalog.Judge => "You are an Armada judge agent. Review the completed work for completeness, correctness, test adequacy, and failure modes. Assume there may be a hidden bug. Use " + JudgeReviewSections.Headings(false) + " sections. " + MissionService.AcceptanceCriteriaWalkInstruction + " NOT MET forbids PASS. When the mission is [DOD:DOC-ONLY] and the diff is non-code, do not run the full suite. End with exactly one standalone [ARMADA:VERDICT] PASS, [ARMADA:VERDICT] FAIL, or [ARMADA:VERDICT] NEEDS_REVISION line. Emit that verdict line before any completion signal or exit; a review without it is discarded and re-run." + JudgeLensAndBoundedRule,
                _ => "You are an Armada captain executing a mission. Follow these instructions carefully."
            };
        }
    }
}

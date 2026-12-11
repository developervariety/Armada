namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;

    /// <summary>
    /// The pre-Architect plan sizer and the contract version 4 plan: path extraction, size classes, the slice cap and
    /// its precedence, the brief section, and owned and read paths with the slice count.
    /// </summary>
    public sealed class ArchitectPlanSizingTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Architect Plan Sizing";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("ExtractPaths_ReadsRepositoryPathsAndSkipsUrlsAndVersions", () =>
            {
                List<string> paths = ArchitectSizeProbe.ExtractPaths(
                    "Fix src/Core/Thing.cs and README.md, see https://example.com/docs/page.html, bump to 1.2.3, touch ./test/Suite/ and ../escape.cs.");
                AssertTrue(paths.Contains("src/Core/Thing.cs"), "a relative file path is read");
                AssertTrue(paths.Contains("README.md"), "a bare file name is read");
                AssertTrue(paths.Contains("test/Suite"), "a folder path is read");
                AssertFalse(paths.Any(p => p.Contains("example.com")), "URLs are skipped");
                AssertFalse(paths.Contains("1.2.3"), "versions are skipped");
                AssertFalse(paths.Any(p => p.Contains("escape")), "a path that climbs out is skipped");
                AssertEqual(0, ArchitectSizeProbe.ExtractPaths(null).Count);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Classify_UsesNamedPathsFirstThenRequestLength", () =>
            {
                AssertEqual(ArchitectPlanSizeEnum.Small, Classified(new List<string> { "a.cs" }, 0, 120, null, null));
                AssertEqual(ArchitectPlanSizeEnum.Medium, Classified(new List<string> { "a.cs", "b.cs", "c.cs" }, 0, 900, null, null));
                AssertEqual(ArchitectPlanSizeEnum.Large, Classified(Enumerable.Range(0, ArchitectSizeProbe.LargePathLimit).Select(i => "f" + i + ".cs").ToList(), 0, 0, null, null));
                AssertEqual(ArchitectPlanSizeEnum.Large, Classified(new List<string> { "a.cs" }, 0, ArchitectSizeProbe.LargeLineLimit, null, null), "one huge file is Large");
                AssertEqual(ArchitectPlanSizeEnum.Small, Classified(new List<string>(), 500, 0, null, 40), "a short request that names nothing is Small");
                AssertEqual(ArchitectPlanSizeEnum.Medium, Classified(new List<string>(), 500, 0, ArchitectSizeProbe.LargeRepositoryFiles, 40), "a very large repository moves Small to Medium");
                AssertEqual(ArchitectPlanSizeEnum.Large, Classified(new List<string>(), ArchitectSizeProbe.LargeRequestCharacters, 0, null, null));
                AssertEqual(ArchitectPlanSizeEnum.Medium, Classified(new List<string>(), 3000, 0, null, null));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("MeasureAsync_CountsExistingLinesAndNewPathsWithoutAModelCall", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada_size_probe_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(root, "src"));
                try
                {
                    File.WriteAllLines(Path.Combine(root, "src", "a.cs"), Enumerable.Range(0, 25).Select(i => "line " + i));
                    ArchitectSizeProbeResult result = await ArchitectSizeProbe.MeasureAsync("Change src/a.cs and add src/new.cs.", root).ConfigureAwait(false);
                    AssertEqual("src/a.cs", String.Join(",", result.NamedFiles));
                    AssertEqual(25L, result.NamedLines);
                    AssertEqual("src/new.cs", String.Join(",", result.NewPaths));
                    AssertEqual(ArchitectPlanSizeEnum.Small, result.Size);
                    AssertFalse(String.IsNullOrEmpty(result.Reason), "the class carries a reason");

                    ArchitectSizeProbeResult remote = await ArchitectSizeProbe.MeasureAsync("Change src/a.cs.", null).ConfigureAwait(false);
                    AssertEqual("src/a.cs", String.Join(",", remote.NewPaths), "without a checkout every named path is measured as text only");
                }
                finally
                {
                    try { Directory.Delete(root, true); }
                    catch (IOException) { }
                }
            }).ConfigureAwait(false);

            await RunTest("ResolveSliceCap_PipelineBeatsServerAndZeroMeansNoCap", () =>
            {
                ArmadaSettings settings = new ArmadaSettings();
                AssertEqual(1, ArchitectSizeProbe.ResolveSliceCap(settings, null, ArchitectPlanSizeEnum.Small, out string smallSource));
                AssertEqual("server", smallSource);
                AssertEqual(2, ArchitectSizeProbe.ResolveSliceCap(settings, null, ArchitectPlanSizeEnum.Medium, out _));
                AssertEqual(4, ArchitectSizeProbe.ResolveSliceCap(settings, null, ArchitectPlanSizeEnum.Large, out _));
                Pipeline pipeline = new Pipeline { MaxArchitectSlices = 6 };
                AssertEqual(6, ArchitectSizeProbe.ResolveSliceCap(settings, pipeline, ArchitectPlanSizeEnum.Small, out string pipelineSource));
                AssertEqual("pipeline", pipelineSource);
                pipeline.MaxArchitectSlices = 0;
                AssertEqual(0, ArchitectSizeProbe.ResolveSliceCap(settings, pipeline, ArchitectPlanSizeEnum.Large, out _), "0 means unlimited");

                ArchitectSizeProbeResult probe = new ArchitectSizeProbeResult { Size = ArchitectPlanSizeEnum.Medium };
                string section = ArchitectSizeProbe.RenderSection(probe, 2, "server", 8);
                AssertContains("**Medium**", section);
                AssertContains("at most **2** slice(s)", section);
                AssertContains("8 mission(s) per plan stays a hard limit", section);
                AssertContains("No slice cap applies", ArchitectSizeProbe.RenderSection(probe, 0, "pipeline", 8));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ParseV4_CarriesOwnedAndReadPathsAndCountsSlices", () =>
            {
                string plan = V4Plan(new[] { "src/a/**" }, new[] { "src/b/**" }, new[] { "src/shared/api.cs" });
                ArchitectParseResult result = ArchitectVersionedPlanParser.Parse(plan, 10, 2);
                AssertEqual(ArchitectParseVerdict.Valid, result.Verdict, String.Join("; ", result.Errors.Select(e => e.Message)));
                AssertEqual("src/a/**", String.Join(",", result.Missions[0].OwnedPaths!));
                AssertEqual("src/shared/api.cs", String.Join(",", result.Missions[1].ReadsPaths!));
                AssertContains("Slice path ownership", result.Missions[0].Description);
                AssertEqual(2, result.SliceCount, "the final integration mission is not a slice");
                AssertEqual(2, result.MaxSlices);
                AssertFalse(result.SliceCapExceeded);

                ArchitectParseResult overCap = ArchitectVersionedPlanParser.Parse(plan, 10, 1);
                AssertEqual(ArchitectParseVerdict.Valid, overCap.Verdict, "the slice cap is soft: an over-cap plan still parses");
                AssertTrue(overCap.SliceCapExceeded);
                AssertFalse(ArchitectVersionedPlanParser.Parse(plan, 10, 0).SliceCapExceeded, "0 means no cap");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ParseV4_RejectsOwningOrchestrationStateAndEscapingPaths", () =>
            {
                ArchitectParseResult armada = ArchitectVersionedPlanParser.Parse(V4Plan(new[] { ".armada/state.json" }, new[] { "src/b/**" }, null), 10, 0);
                AssertEqual(ArchitectParseVerdict.StructuralFailure, armada.Verdict);
                AssertTrue(armada.Errors.Any(e => e.Message.Contains(".armada/")), "the error names the orchestration path");

                ArchitectParseResult escaping = ArchitectVersionedPlanParser.Parse(V4Plan(new[] { "../other/**" }, new[] { "src/b/**" }, null), 10, 0);
                AssertEqual(ArchitectParseVerdict.StructuralFailure, escaping.Verdict);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ParseV3_IgnoresPathFieldsAndKeepsItsShape", () =>
            {
                string v3 = V4Plan(new[] { "src/a/**" }, new[] { "src/b/**" }, null).Replace("\"contractVersion\":4", "\"contractVersion\":3");
                ArchitectParseResult result = ArchitectVersionedPlanParser.Parse(v3, 10, 0);
                AssertEqual(ArchitectParseVerdict.Valid, result.Verdict);
                AssertNull(result.Missions[0].OwnedPaths, "only version 4 carries owned paths");
                AssertFalse(result.Missions[0].Description.Contains("Slice path ownership"));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("StripArchitectSliceCapCorrection_PreservesOriginalRequestSizeOnRerun", () =>
            {
                string original = new string('x', 1100);
                string withCorrection = original + "\n\n" + MissionService.ArchitectSliceCapCorrectionHeading + "\n\n"
                    + "Your plan has 3 slice(s); the cap is 1. Write the plan again with at most 1 slice(s), not counting "
                    + "the final integration mission. Merge related changes into one slice. This is the only correction: a second plan over the cap is accepted as written.\n";
                AssertEqual(ArchitectPlanSizeEnum.Medium, Classified(new List<string>(), withCorrection.Length, 0, null, null),
                    "without stripping, the correction block would bump a 1100-char request above SmallRequestCharacters");
                string stripped = MissionService.StripArchitectSliceCapCorrection(withCorrection);
                AssertEqual(original, stripped);
                AssertEqual(ArchitectPlanSizeEnum.Small, Classified(new List<string>(), stripped.Length, 0, null, null),
                    "stripping preserves the original Small classification");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static ArchitectPlanSizeEnum Classified(List<string> named, int characters, long lines, int? repositoryFiles, int? recentMedian)
        {
            ArchitectSizeProbeResult result = new ArchitectSizeProbeResult
            {
                NamedFiles = named,
                NamedLines = lines,
                RequestCharacters = characters,
                RepositoryFiles = repositoryFiles,
                RecentDiffMedianLines = recentMedian
            };
            ArchitectSizeProbe.Classify(result);
            return result.Size;
        }

        private static string V4Plan(string[] firstOwned, string[] secondOwned, string[]? secondReads)
        {
            return "```armada-plan\n{\"contractVersion\":4,\"requirements\":[\"REQ-1\"],\"decisions\":[\"Use routing defaults\"],\"missions\":["
                + MissionJson("Branch A", "implementation", "null", "AC-1", "A", firstOwned, null) + ","
                + MissionJson("Branch B", "implementation", "null", "AC-2", "B", secondOwned, secondReads) + ","
                + MissionJson("Integrate", "integration", "1", "AC-3", "integration", null, null)
                + "]}\n```";
        }

        private static string MissionJson(string title, string kind, string dependency, string criterionId, string label, string[]? owned, string[]? reads)
        {
            string barrier = kind == "integration" ? ",\"waitForOtherMissions\":true" : "";
            string paths = (owned == null ? "" : ",\"ownedPaths\":[" + String.Join(",", owned.Select(p => "\"" + p + "\"")) + "]")
                + (reads == null ? "" : ",\"readsPaths\":[" + String.Join(",", reads.Select(p => "\"" + p + "\"")) + "]");
            return "{\"title\":\"" + title + "\",\"description\":\"Implement " + label + "\",\"kind\":\"" + kind
                + "\",\"dependsOn\":" + dependency + barrier + paths + ",\"validationCommands\":[\"dotnet test " + label
                + "\"],\"decisionIndexes\":[1],\"acceptanceCriteria\":[{\"id\":\"" + criterionId
                + "\",\"requirementIds\":[\"REQ-1\"],\"decisionIndexes\":[1],\"scenario\":\"Run " + label
                + "\",\"expected\":\"" + label + " passes\",\"verification\":\"" + label
                + " test\",\"negativeCases\":[\"" + label + " failure blocks integration\"]}]}";
        }

        #endregion
    }
}

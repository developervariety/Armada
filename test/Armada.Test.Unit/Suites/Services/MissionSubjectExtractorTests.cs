namespace Armada.Test.Unit.Suites.Services
{
    using System.Collections.Generic;
    using Armada.Core.Services;
    using Armada.Test.Common;

    /// <summary>
    /// Unit tests for the path and identifier subject extractor that feeds the mission git-anchors block.
    /// </summary>
    public class MissionSubjectExtractorTests : TestSuite
    {
        #region Public-Members

        /// <summary>Suite name.</summary>
        public override string Name => "Mission Subject Extractor";

        #endregion

        #region Protected-Methods

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("Numeric load measurements do not consume git anchor slots", () =>
            {
                List<string> paths = MissionSubjectExtractor.ExtractPaths(
                    "Load average 23.38/22.20/12.31. Read src/v1.2/Packet.cs and 2024/07/Parser.cs.");
                AssertEqual(2, paths.Count, "Only the two source paths are anchor subjects.");
                AssertEqual("src/v1.2/Packet.cs", paths[0], "A versioned directory remains valid.");
                AssertEqual("2024/07/Parser.cs", paths[1], "Numeric directories retain a source file.");
            });

            await RunTest("Plain repo-relative path is extracted unchanged", () =>
            {
                List<string> paths = MissionSubjectExtractor.ExtractPaths(
                    "Fix the decoder in src/ExampleApp/Core/SpnDecoder.cs.");

                AssertEqual(1, paths.Count, "path count");
                AssertEqual("src/ExampleApp/Core/SpnDecoder.cs", paths[0], "extracted path");
            });

            await RunTest("a-prefixed and b-prefixed diff paths collapse to one repository path", () =>
            {
                string text =
                    "diff --git a/src/ExampleApp/SpnDecoder.cs b/src/ExampleApp/SpnDecoder.cs\n" +
                    "index 0000000..abcdef1\n" +
                    "--- a/src/ExampleApp/SpnDecoder.cs\n" +
                    "+++ b/src/ExampleApp/SpnDecoder.cs\n";

                List<string> paths = MissionSubjectExtractor.ExtractPaths(text);

                AssertEqual(1, paths.Count, "a/b pair must de-duplicate to a single path");
                AssertEqual("src/ExampleApp/SpnDecoder.cs", paths[0], "diff prefix stripped");
            });

            await RunTest("a-prefixed path stays intact when no diff is embedded", () =>
            {
                // A repository may genuinely own a top-level `a/` folder; without a diff header the
                // prefix is a real path segment and must not be stripped.
                List<string> paths = MissionSubjectExtractor.ExtractPaths(
                    "Update the shader at a/shaders/BlurShader.cs.");

                AssertEqual(1, paths.Count, "path count");
                AssertEqual("a/shaders/BlurShader.cs", paths[0], "prefix preserved outside a diff");
            });

            await RunTest("Parent-traversal sibling path is not extracted as an anchor subject", () =>
            {
                List<string> paths = MissionSubjectExtractor.ExtractPaths(
                    "Cross-check against ../ExampleSibling/output/decompiled-src/SampleDecoder.cs.");

                AssertEqual(0, paths.Count, "sibling path outside the repository is skipped");
            });

            await RunTest("A bare file name is a path subject only when the text cites lines in it", () =>
            {
                List<string> paths = MissionSubjectExtractor.ExtractPaths(
                    "Read Ledger.cs:12-14 and src/Main.cs, then see Notes.md, https://example.com:8443/x and host.example.com.");

                AssertEqual(2, paths.Count, "only the cited bare name and the directory path are subjects: " + string.Join(", ", paths));
                AssertEqual("Ledger.cs", paths[0], "the cited bare name is taken in text order");
                AssertEqual("src/Main.cs", paths[1], "the directory path follows");
            });

            await RunTest("Diff hunk markers and index lines produce no paths", () =>
            {
                List<string> paths = MissionSubjectExtractor.ExtractPaths(
                    "@@ -1,4 +1,5 @@\nindex 1234567..89abcde 100644\n");

                AssertEqual(0, paths.Count, "hunk and index lines yield no anchor subjects");
            });

            await RunTest("Paths are returned in first-appearance order and capped at the maximum", () =>
            {
                string text = string.Join("\n",
                    "src/Alpha.cs",
                    "src/Beta.cs",
                    "src/Gamma.cs",
                    "src/Delta.cs",
                    "src/Epsilon.cs",
                    "src/Zeta.cs",
                    "src/Eta.cs",
                    "src/Theta.cs",
                    "src/Iota.cs",
                    "src/Kappa.cs");

                List<string> paths = MissionSubjectExtractor.ExtractPaths(text);

                AssertEqual(MissionSubjectExtractor.MaxPaths, paths.Count, "capped at MaxPaths");
                AssertEqual("src/Alpha.cs", paths[0], "first path");
                AssertEqual("src/Theta.cs", paths[paths.Count - 1], "eighth path is the last one kept");
                AssertFalse(paths.Contains("src/Iota.cs"), "paths beyond the cap are not extracted");
            });

            await RunTest("Sibling source-tree markers are recognised as paths outside the repository", () =>
            {
                AssertTrue(MissionSubjectExtractor.IsExternalSourceTreePath(
                    "output/decompiled-src/ExampleVendor.Core/ExampleDecoder.cs"),
                    "a decompiled tree is a source to read, not a path to create");
                AssertTrue(MissionSubjectExtractor.IsExternalSourceTreePath(
                    "output/decompiled-src-clean/ExampleVendor/Widget.cs"),
                    "the clean variant is the same tree");
                AssertTrue(MissionSubjectExtractor.IsExternalSourceTreePath(
                    "output/vendor-export/items.json"),
                    "an extractor export lives beside the dock");
                AssertTrue(MissionSubjectExtractor.IsExternalSourceTreePath(
                    "output/decrypted-example/Catalog.xml"),
                    "a decrypted catalogue tree is provisioned, not committed");
            });

            await RunTest("An ordinary repository path is not mistaken for a sibling source tree", () =>
            {
                AssertFalse(MissionSubjectExtractor.IsExternalSourceTreePath(
                    "src/Example/Example.Core/Vendor/WidgetDecoder.cs"),
                    "a normal source path must keep the new-work wording");
                AssertFalse(MissionSubjectExtractor.IsExternalSourceTreePath(
                    "src/Example/Exporter/CatalogExporter.cs"),
                    "a marker inside a FILE name is not a tree that lives elsewhere");
                AssertFalse(MissionSubjectExtractor.IsExternalSourceTreePath(null),
                    "no path is not an external path");
            });
        }

        #endregion
    }
}

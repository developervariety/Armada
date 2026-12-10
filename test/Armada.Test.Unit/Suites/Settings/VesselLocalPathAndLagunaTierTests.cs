namespace Armada.Test.Unit.Suites.Settings
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server.Mcp;
    using Armada.Test.Common;
    using FleetRoutingSettings = global::Test.Shared.Infrastructure.FleetRoutingSettings;

    /// <summary>
    /// Covers two related fleet-management gaps:
    /// (a) armada_update_vessel must be able to repoint Vessel.LocalPath -- without it a renamed or
    ///     relocated bare repo leaves DockService resolving the stale path and re-cloning into it;
    /// (b) every captain-backed model classifies into a tier, and an eligible-but-unproven model is
    ///     never promoted into the within-tier preference order. A model that classifies to no tier
    ///     can only be reached by an exact literal pin, so tier routing silently skips it.
    /// </summary>
    public class VesselLocalPathAndLagunaTierTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "VesselLocalPathAndLagunaTier";

        // The retired fleet tier of a model after the tier record migration: Premium is high, Standard is mid,
        // and a model the fleet settings do not classify is Economy (null here).
        private static string? FleetTier(string model)
        {
            Captain captain = FleetRoutingSettings.ApplyTierTo(new Captain("fleet-tier") { Model = model });
            if (captain.Tier == CaptainTierEnum.Premium) return "high";
            if (captain.Tier == CaptainTierEnum.Standard || (captain.Tier == null && CaptainTierSelector.ClassifyModel(model) == CaptainTierEnum.Standard)) return "mid";
            if (captain.Tier == null && CaptainTierSelector.ClassifyModel(model) == CaptainTierEnum.Premium) return "high";
            return null;
        }

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            JsonSerializerOptions opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            await RunTest("VesselUpdateArgs_LocalPath_Deserializes", () =>
            {
                VesselUpdateArgs args = JsonSerializer.Deserialize<VesselUpdateArgs>(
                    "{\"vesselId\":\"vsl_x\",\"localPath\":\"E:/armada/repos/ExampleVessel.git\"}", opts)!;
                AssertEqual("vsl_x", args.VesselId, "vesselId should round-trip");
                AssertEqual("E:/armada/repos/ExampleVessel.git", args.LocalPath, "localPath should deserialize");
                return Task.CompletedTask;
            });

            await RunTest("VesselUpdateArgs_LocalPath_OmittedStaysNull", () =>
            {
                VesselUpdateArgs args = JsonSerializer.Deserialize<VesselUpdateArgs>(
                    "{\"vesselId\":\"vsl_x\",\"name\":\"ExampleVessel\"}", opts)!;
                AssertNull(args.LocalPath, "Omitted localPath must stay null so the handler leaves it unchanged");
                return Task.CompletedTask;
            });

            await RunTest("VesselUpdateArgs_LocalPath_IndependentOfWorkingDirectory", () =>
            {
                VesselUpdateArgs args = JsonSerializer.Deserialize<VesselUpdateArgs>(
                    "{\"vesselId\":\"vsl_x\",\"workingDirectory\":\"E:/project/Tools/ExampleVessel\",\"localPath\":\"E:/armada/repos/ExampleVessel.git\"}",
                    opts)!;
                AssertEqual("E:/project/Tools/ExampleVessel", args.WorkingDirectory, "workingDirectory should be independent");
                AssertEqual("E:/armada/repos/ExampleVessel.git", args.LocalPath, "localPath should be independent");
                return Task.CompletedTask;
            });

            await RunTest("MidPreferenceOrder_IsEmpty_AllWorkerModelsEqual", () =>
            {
                ModelTierSettings s = FleetRoutingSettings.CreateRetiredModelTier();
                AssertTrue(s.RetiredWithinTierPreferenceOrder!.TryGetValue("mid", out var order), "mid order must exist");
                AssertEqual(0, order!.Count, "all worker models are equal: the mid preference order is empty");
                return Task.CompletedTask;
            });

            await RunTest("ChallengerPool_HasCapabilityProfiles", () =>
            {
                ModelTierSettings s = FleetRoutingSettings.CreateModelTier();
                foreach (string m in new[]
                {
                    "opencode-go/deepseek-v4-flash",
                    "gpt-5.6-luna", "opencode-go/deepseek-v4-flash", "example/mid-audit",
                    "claude-fable-5", "claude-opus-5", "gpt-5.6-sol"
                })
                {
                    AssertTrue(s.ModelCapabilityProfiles.ContainsKey(m), m + " needs a capability profile");
                }
                return Task.CompletedTask;
            });

            await RunTest("ConfiguredModels_AllClassify", () =>
            {
                string[] models = new string[]
                {
                    "gpt-5.6-luna",
                    "opencode-go/deepseek-v4-flash", "example/mid-audit",
                    "claude-fable-5",
                    "claude-opus-4-7", "claude-opus-4-8", "claude-opus-5",
                    "gpt-5.6-sol"
                };
                string[] tiers = new string[]
                {
                    "mid", "mid", "mid", "high", "high", "high", "high", "high"
                };
                for (int i = 0; i < models.Length; i++)
                {
                    AssertEqual(tiers[i], FleetTier(models[i]),
                        models[i] + " must classify " + tiers[i]);
                }
                return Task.CompletedTask;
            });

            await RunTest("ClassifyModel_TableAcrossVendorsAndVersions_GptSixAndLaterPremium_O3O4OnlyAsModelNames_GeminiPremiumNeedsPro", () =>
            {
                Dictionary<string, CaptainTierEnum> table = new Dictionary<string, CaptainTierEnum>(StringComparer.Ordinal)
                {
                    ["claude-opus-5-5"] = CaptainTierEnum.Premium,
                    ["claude-opus-4-8"] = CaptainTierEnum.Premium,
                    ["gpt-5"] = CaptainTierEnum.Premium,
                    ["gpt-5.2"] = CaptainTierEnum.Premium,
                    ["gpt-6"] = CaptainTierEnum.Premium,
                    ["gpt-6.1"] = CaptainTierEnum.Premium,
                    ["gpt-7.0-codex"] = CaptainTierEnum.Premium,
                    ["gpt-10"] = CaptainTierEnum.Premium,
                    ["openai/gpt-6.1"] = CaptainTierEnum.Premium,
                    ["o3"] = CaptainTierEnum.Premium,
                    ["o3-pro"] = CaptainTierEnum.Premium,
                    ["openai/o4"] = CaptainTierEnum.Premium,
                    ["gemini-2.5-pro"] = CaptainTierEnum.Premium,
                    ["gemini-3-pro"] = CaptainTierEnum.Premium,
                    ["gpt-6.1-mini"] = CaptainTierEnum.Economy,
                    ["gpt-5-nano"] = CaptainTierEnum.Economy,
                    ["o4-mini"] = CaptainTierEnum.Economy,
                    ["gemini-2.5-flash"] = CaptainTierEnum.Economy,
                    ["claude-haiku-5-5"] = CaptainTierEnum.Economy,
                    ["gpt-oss:120b"] = CaptainTierEnum.Economy,
                    ["deepseek-v4.1-flash"] = CaptainTierEnum.Economy,
                    ["inkling-2-mini"] = CaptainTierEnum.Economy,
                    ["claude-sonnet-5-5"] = CaptainTierEnum.Standard,
                    ["gpt-4.1"] = CaptainTierEnum.Standard,
                    ["gpt-4o"] = CaptainTierEnum.Standard,
                    ["gemini-2.5"] = CaptainTierEnum.Standard,
                    ["gemini-pro-vision"] = CaptainTierEnum.Standard,
                    ["deepseek-v4-pro:0813"] = CaptainTierEnum.Standard,
                    ["qwen3-o3-merge"] = CaptainTierEnum.Standard,
                    ["photo4-model"] = CaptainTierEnum.Standard
                };
                List<string> wrong = table.Where(pair => CaptainTierSelector.ClassifyModel(pair.Key) != pair.Value)
                    .Select(pair => pair.Key + " => " + CaptainTierSelector.ClassifyModel(pair.Key) + " (want " + pair.Value + ")").ToList();
                AssertTrue(wrong.Count == 0, String.Join("; ", wrong));

                AssertEqual(CaptainTierEnum.Standard, CaptainTierSelector.ClassifyKnownFamily("gemini-2.5"), "a Gemini model without -pro is a known Standard family");
                AssertNull(CaptainTierSelector.ClassifyKnownFamily("qwen3-o3-merge"), "o3 inside another model's name names no known family");
                return Task.CompletedTask;
            });
        }
    }
}

namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;

    /// <summary>
    /// The served context window picks a persona prompt variant unless the operator chose one, and assignment holds a
    /// captain whose window cannot fit the mission's prompt. An unknown window keeps current behaviour.
    /// </summary>
    public sealed class ServedContextPromptTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Served Context Prompt";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("The served window selects Compact, Lean or the full prompt at the configured thresholds", () =>
            {
                int compact = ArmadaSettings.DefaultPromptVariantCompactMaxContextTokens;
                int lean = ArmadaSettings.DefaultPromptVariantLeanMaxContextTokens;
                AssertEqual(32768, compact, "the Compact threshold defaults to 32768");
                AssertEqual(65536, lean, "the Lean threshold defaults to 65536");
                AssertEqual(PersonaPromptVariantEnum.Current, ServedContextPromptVariant.ForServedContext(null, compact, lean), "an unknown window keeps the full prompt");
                AssertEqual(PersonaPromptVariantEnum.Compact, ServedContextPromptVariant.ForServedContext(32768, compact, lean), "at the Compact threshold");
                AssertEqual(PersonaPromptVariantEnum.Lean, ServedContextPromptVariant.ForServedContext(32769, compact, lean), "just above Compact");
                AssertEqual(PersonaPromptVariantEnum.Lean, ServedContextPromptVariant.ForServedContext(65536, compact, lean), "at the Lean threshold");
                AssertEqual(PersonaPromptVariantEnum.Current, ServedContextPromptVariant.ForServedContext(65537, compact, lean), "above Lean");
                AssertEqual(PersonaPromptVariantEnum.Lean, ServedContextPromptVariant.ForServedContext(8192, 0, lean), "a zero Compact threshold turns Compact off");
                AssertEqual(PersonaPromptVariantEnum.Current, ServedContextPromptVariant.ForServedContext(8192, 0, 0), "both thresholds off keeps the full prompt");
            });

            await RunTest("An operator's variant or template always wins over the served window", () =>
            {
                PersonaOverride chosen = new PersonaOverride { PersonaName = "Worker", PromptVariant = PersonaPromptVariantEnum.Lean };
                AssertTrue(Object.ReferenceEquals(chosen, ServedContextPromptVariant.Apply("Worker", chosen, 4096, 32768, 65536)), "an operator variant is kept");

                PersonaOverride template = new PersonaOverride { PersonaName = "Worker", PromptTemplateName = "persona.worker.custom" };
                AssertTrue(Object.ReferenceEquals(template, ServedContextPromptVariant.Apply("Worker", template, 4096, 32768, 65536)), "an operator template is kept");

                PersonaOverride instructions = new PersonaOverride { PersonaName = "Worker", AdditionalInstructions = "Use tabs." };
                PersonaOverride? applied = ServedContextPromptVariant.Apply("Worker", instructions, 4096, 32768, 65536);
                AssertNotNull(applied, "a small window applies a variant");
                AssertEqual(PersonaPromptVariantEnum.Compact, applied!.PromptVariant, "a 4096-token window selects Compact");
                AssertEqual("Use tabs.", applied.AdditionalInstructions, "the operator's additional instructions are kept");

                AssertNull(ServedContextPromptVariant.Apply("Worker", null, null, 32768, 65536), "an unknown window adds no override");
                AssertNull(ServedContextPromptVariant.Apply("Worker", null, 131072, 32768, 65536), "a large window adds no override");
            });

            await RunTest("A captain whose window cannot hold the prompt is held with context_too_small, and an unknown window is never held", () =>
            {
                Mission mission = new Mission("Large brief", new string('x', 200000));
                mission.Persona = "Worker";
                AssertTrue(MissionPromptFit.EstimatePromptTokens(mission) > 62500, "the estimate covers the description");
                AssertFalse(MissionPromptFit.Fits(mission, 32768), "a 32768-token window cannot hold about 65000 tokens");
                AssertTrue(MissionPromptFit.Fits(mission, 131072), "a 131072-token window can");
                AssertTrue(MissionPromptFit.Fits(mission, null), "an unknown window always fits");
                AssertContains("cannot hold the prompt", MissionPromptFit.IneligibilityReason(mission, 32768) ?? String.Empty, "the reason names the cause");

                Captain captain = new Captain("ctx-captain");
                captain.State = CaptainStateEnum.Idle;
                string? baseline = CaptainAssignmentEligibility.Evaluate(mission, captain, null, c => false, id => null);
                AssertNull(baseline, "the captain is otherwise eligible");
                AssertNull(CaptainAssignmentEligibility.Evaluate(mission, captain, null, c => false, id => null, c => null),
                    "an unknown window keeps the captain eligible");
                AssertEqual(CaptainAssignmentEligibility.ReasonContextTooSmall,
                    CaptainAssignmentEligibility.Evaluate(mission, captain, null, c => false, id => null, c => 32768),
                    "a small window holds the captain");
                AssertEqual("context_too_small", CaptainAssignmentEligibility.ReasonContextTooSmall, "the hold code is stable");
            });
        }
    }
}

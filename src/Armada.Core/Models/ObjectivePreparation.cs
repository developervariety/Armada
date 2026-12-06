namespace Armada.Core.Models
{
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// Bounded repository preparation that can be delivered to objective dispatch.
    /// </summary>
    public class ObjectivePreparation
    {
        /// <summary>True when dispatch must fail unless the required preparation is verified.</summary>
        public bool RequiredForDispatch { get; set; } = false;

        /// <summary>Claim kinds that must have at least one current evidence-backed claim.</summary>
        public List<ObjectivePreparationClaimKindEnum> RequiredClaimKinds { get; set; } = new List<ObjectivePreparationClaimKindEnum>();

        /// <summary>Sibling repository inputs that the target vessel must provision.</summary>
        public List<ObjectivePreparationSiblingInput> RequiredSiblingInputs { get; set; } = new List<ObjectivePreparationSiblingInput>();

        /// <summary>Explicit input-to-source dependency mappings used to explain or exclude gate-input planning warnings.</summary>
        public List<ObjectiveGateInputSources> GateInputSources { get; set; } = new List<ObjectiveGateInputSources>();

        /// <summary>
        /// What the captain execution environment must provide. Dispatch preview checks each requirement
        /// against the environment captains launch in and blocks on every one that is unavailable.
        /// </summary>
        public ObjectiveExecutionRequirements? ExecutionRequirements { get; set; } = null;

        /// <summary>
        /// Source repository revision inspected during preparation.
        /// </summary>
        public ObjectivePreparationAnchor? Source { get; set; } = null;

        /// <summary>
        /// Target repository revision inspected during preparation.
        /// </summary>
        public ObjectivePreparationAnchor? Target { get; set; } = null;

        /// <summary>
        /// Evidence-backed preparation claims.
        /// </summary>
        public List<ObjectivePreparationClaim> Claims { get; set; } = new List<ObjectivePreparationClaim>();

        /// <summary>
        /// Operator answers to the dispatch-preflight battery. Dispatch is refused while any question
        /// is unanswered, so an objective prepared without recorded answers is not dispatchable.
        /// </summary>
        public ObjectivePreflight Preflight { get; set; } = new ObjectivePreflight();

        /// <summary>Server-managed review draft, separate from recorded dispatch answers.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ObjectivePreflightDraft? PreflightDraft { get; set; } = null;

        /// <summary>
        /// Operator-confirmed pipeline stages the autonomous scheduler drops when it dispatches this
        /// objective. Honoured only when server-issued confirmation identity, time, and proof are present;
        /// a legacy or unconfirmed list makes the scheduler skip the objective instead. Nothing writes
        /// this from the stage-necessity classifier or a refinement summary: a skip is an operator decision.
        /// </summary>
        public StageSkipRequest? StageSkip { get; set; } = null;
    }
}

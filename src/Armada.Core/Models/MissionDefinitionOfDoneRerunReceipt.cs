namespace Armada.Core.Models
{
    /// <summary>One durable gate-only attempt; it never accepts, reopens, hands off or lands work.</summary>
    public sealed class MissionDefinitionOfDoneRerunReceipt
    {
        /// <summary>Dedicated durable event/attempt identity, unrelated to mission creation time.</summary>
        public string RequestId { get; set; } = String.Empty;
        /// <summary>Authenticated requesting operator.</summary>
        public string OperatorId { get; set; } = String.Empty;
        /// <summary>Exact accepted request expectations and reason.</summary>
        public MissionDefinitionOfDoneRerunRequest Request { get; set; } = new();
        /// <summary>Actual command/consumer evaluation result.</summary>
        public DefinitionOfDoneEvaluationRecord Evaluation { get; set; } = new();
        /// <summary>A successful receipt is not mission acceptance or permission to land.</summary>
        public bool NoAutoAcceptance { get; set; } = true;
    }
}

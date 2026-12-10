namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>A built-in prompt-only Mission action an operator can install as an owned action.</summary>
    public sealed class FleetActionBuiltIn
    {
        /// <summary>Stable catalog key.</summary>
        public string Key { get; set; } = String.Empty;
        /// <summary>Name the installed action receives.</summary>
        public string Name { get; set; } = String.Empty;
        /// <summary>What the action does.</summary>
        public string Description { get; set; } = String.Empty;
        /// <summary>Action kind. Built-ins are always Mission actions.</summary>
        public FleetActionKindEnum Kind { get; set; } = FleetActionKindEnum.Mission;
        /// <summary>Whether the action runs report-only by default.</summary>
        public bool ReportOnly { get; set; }
        /// <summary>Prompt template, with the report-only marker line first when <see cref="ReportOnly"/> is true.</summary>
        public string PromptTemplate { get; set; } = String.Empty;
    }
}

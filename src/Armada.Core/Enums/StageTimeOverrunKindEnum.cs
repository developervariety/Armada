namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Which stage time limit a running mission has crossed.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum StageTimeOverrunKindEnum
    {
        /// <summary>No limit is crossed.</summary>
        None,

        /// <summary>The run produced no output within the first-response timeout.</summary>
        FirstResponseTimeout,

        /// <summary>The captain's runs on the stage together exceed the stage budget.</summary>
        OverBudget
    }
}

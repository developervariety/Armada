namespace Armada.Core.Models
{
    using Armada.Core.Enums;

    /// <summary>
    /// The stage time fields of a create or update request. A field the request leaves out keeps the stored value; an
    /// explicit null clears it so the record inherits from the next level again.
    /// </summary>
    public interface IStageTimeWriteRequest
    {
        #region Public-Members

        /// <summary>Requested first-response timeout in milliseconds.</summary>
        int? FirstResponseTimeoutMs { get; }

        /// <summary>True when the request named the first-response timeout, including an explicit null.</summary>
        bool FirstResponseTimeoutMsSupplied { get; }

        /// <summary>Requested stage budget in minutes.</summary>
        int? StageBudgetMinutes { get; }

        /// <summary>True when the request named the stage budget, including an explicit null.</summary>
        bool StageBudgetMinutesSupplied { get; }

        /// <summary>Requested overrun action.</summary>
        OverrunActionEnum? OverrunAction { get; }

        /// <summary>True when the request named the overrun action, including an explicit null.</summary>
        bool OverrunActionSupplied { get; }

        #endregion
    }
}

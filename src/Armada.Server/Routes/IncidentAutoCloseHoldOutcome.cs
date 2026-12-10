namespace Armada.Server.Routes
{
    using System;
    using WatsonWebserver.Core;
    using Armada.Core.Models;

    /// <summary>
    /// The HTTP status and body an incident auto-close hold route returns.
    /// </summary>
    public sealed class IncidentAutoCloseHoldOutcome
    {
        #region Public-Members

        /// <summary>
        /// HTTP status code.
        /// </summary>
        public int StatusCode { get; private set; } = 200;

        /// <summary>
        /// Response body: the incident on success, an <see cref="ApiErrorResponse"/> on refusal.
        /// </summary>
        public object Body { get; private set; } = null!;

        /// <summary>
        /// Refusal code; null on success.
        /// </summary>
        public string? Code { get; private set; } = null;

        /// <summary>
        /// The incident on success; null on refusal.
        /// </summary>
        public Incident? Incident { get; private set; } = null;

        #endregion

        #region Constructors-and-Factories

        private IncidentAutoCloseHoldOutcome()
        {
        }

        /// <summary>
        /// A completed hold or clear.
        /// </summary>
        /// <param name="incident">Stored incident.</param>
        /// <returns>The outcome.</returns>
        public static IncidentAutoCloseHoldOutcome Ok(Incident incident)
        {
            if (incident == null) throw new ArgumentNullException(nameof(incident));
            return new IncidentAutoCloseHoldOutcome { StatusCode = 200, Body = incident, Incident = incident };
        }

        /// <summary>
        /// A refused hold or clear. Nothing changed.
        /// </summary>
        /// <param name="statusCode">HTTP status code.</param>
        /// <param name="error">API result.</param>
        /// <param name="message">Reason.</param>
        /// <param name="code">Refusal code.</param>
        /// <returns>The outcome.</returns>
        public static IncidentAutoCloseHoldOutcome Refused(int statusCode, ApiResultEnum error, string message, string code)
        {
            return new IncidentAutoCloseHoldOutcome
            {
                StatusCode = statusCode,
                Code = code,
                Body = new ApiErrorResponse { Error = error, Message = message, Data = new { Code = code } }
            };
        }

        #endregion
    }
}

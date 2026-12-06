namespace Armada.Core.Models
{
    /// <summary>
    /// Represents the authenticated identity context for a request.
    /// Populated by the authentication service and passed to handlers.
    /// </summary>
    public class AuthContext
    {
        #region Public-Members

        /// <summary>
        /// Whether the request is authenticated.
        /// </summary>
        public bool IsAuthenticated { get; set; } = false;

        /// <summary>
        /// Tenant identifier of the authenticated user.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// User identifier of the authenticated user.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Whether the authenticated user has admin privileges.
        /// </summary>
        public bool IsAdmin { get; set; } = false;

        /// <summary>
        /// Whether the authenticated user has tenant-scoped admin privileges.
        /// </summary>
        public bool IsTenantAdmin { get; set; } = false;

        /// <summary>
        /// Authentication method used: "Bearer", "Session", "ApiKey", or null.
        /// </summary>
        public string? AuthMethod { get; set; } = null;

        /// <summary>
        /// Credential identifier used for bearer-token authentication when available.
        /// </summary>
        public string? CredentialId { get; set; } = null;

        /// <summary>
        /// Human-readable principal label for diagnostics and request history.
        /// </summary>
        public string? PrincipalDisplay { get; set; } = null;

        /// <summary>
        /// The mission a captain credential was issued to, when the caller is a captain's launch-configured
        /// connection; null for operators and every other credential. Policies that depend on the calling
        /// mission read it here instead of trusting a mission id passed as a tool argument.
        /// </summary>
        public string? MissionId { get; set; } = null;

        /// <summary>Private validated mission credential binding. Never serialized, logged or returned to clients.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? MissionCredentialFingerprint { get; internal set; }


        /// <summary>Saved Ask thread scope for a one-turn MCP credential.</summary>
        public string? AskThreadId { get; set; } = null;

        /// <summary>Saved Ask request scope for a one-turn MCP credential.</summary>
        public string? AskTurnId { get; set; } = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate (unauthenticated by default).
        /// </summary>
        public AuthContext()
        {
        }

        /// <summary>
        /// Create an authenticated context.
        /// </summary>
        /// <param name="tenantId">Tenant identifier.</param>
        /// <param name="userId">User identifier.</param>
        /// <param name="isAdmin">Admin flag.</param>
        /// <param name="isTenantAdmin">Tenant admin flag.</param>
        /// <param name="authMethod">Authentication method.</param>
        /// <param name="credentialId">Optional credential identifier.</param>
        /// <param name="principalDisplay">Optional principal display name.</param>
        /// <returns>Authenticated AuthContext.</returns>
        public static AuthContext Authenticated(
            string tenantId,
            string userId,
            bool isAdmin,
            bool isTenantAdmin,
            string authMethod,
            string? credentialId = null,
            string? principalDisplay = null)
        {
            return new AuthContext
            {
                IsAuthenticated = true,
                TenantId = tenantId,
                UserId = userId,
                IsAdmin = isAdmin,
                IsTenantAdmin = isTenantAdmin,
                AuthMethod = authMethod,
                CredentialId = credentialId,
                PrincipalDisplay = principalDisplay
            };
        }

        #endregion
    }
}

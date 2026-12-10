namespace Armada.Core.Enums
{
    using System.Runtime.Serialization;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Outcome of one attempt to renew a Claude Code subscription sign-in in an account's login home.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ClaudeCredentialRenewalOutcomeEnum
    {
        /// <summary>
        /// The account has not opted in, or is not a Claude Code account with a login home. Nothing was read or sent.
        /// </summary>
        [EnumMember(Value = "Disabled")]
        Disabled,

        /// <summary>
        /// The access token does not expire within the renewal lead time. Nothing was sent.
        /// </summary>
        [EnumMember(Value = "NotNeeded")]
        NotNeeded,

        /// <summary>
        /// A running captain or another renewal holds the login home. Nothing was sent, because refresh tokens rotate
        /// and two holders of one refresh token would sign the login out.
        /// </summary>
        [EnumMember(Value = "InUse")]
        InUse,

        /// <summary>
        /// The sign-in was renewed and the new login was saved.
        /// </summary>
        [EnumMember(Value = "Renewed")]
        Renewed,

        /// <summary>
        /// The provider refused the refresh token, or the saved login cannot be renewed. Only a new login clears it.
        /// </summary>
        [EnumMember(Value = "Rejected")]
        Rejected,

        /// <summary>
        /// The renewal did not complete (network, timeout, an unexpected answer, or a write failure). The saved login
        /// is unchanged unless the report says otherwise.
        /// </summary>
        [EnumMember(Value = "Failed")]
        Failed,

        /// <summary>
        /// The login file is a symbolic link or reparse point, so it is neither read nor written.
        /// </summary>
        [EnumMember(Value = "CredentialLink")]
        CredentialLink
    }
}

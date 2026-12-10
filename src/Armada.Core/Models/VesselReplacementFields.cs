namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// The fields a vessel replacement body (<c>PUT /api/v1/vessels/{id}</c>, WebSocket <c>update_vessel</c>) must
    /// carry. An update replaces the whole vessel, so a body that sends only the setting being changed would store a
    /// vessel without a repository URL, or under the default name. Each surface reads the same body into this class,
    /// with the serializer options it reads the <see cref="Vessel"/> with, and refuses the update when
    /// <see cref="MissingFieldsMessage"/> names a missing field, before the body is read as a <see cref="Vessel"/> or
    /// anything is written.
    /// </summary>
    public sealed class VesselReplacementFields
    {
        #region Public-Members

        /// <summary>
        /// Vessel name, or null when the body omits it.
        /// </summary>
        public string? Name { get; set; } = null;

        /// <summary>
        /// Repository URL, or null when the body omits it.
        /// </summary>
        public string? RepoUrl { get; set; } = null;

        /// <summary>
        /// Default branch. It keeps the vessel default when the body omits it, and is null only when the body sends null.
        /// </summary>
        public string? DefaultBranch { get; set; } = "main";

        #endregion

        #region Public-Methods

        /// <summary>
        /// The names of the required fields the body lacks: <c>Name</c> and <c>RepoUrl</c> when omitted, null or
        /// blank, and <c>DefaultBranch</c> when sent null or blank.
        /// </summary>
        /// <param name="fields">The body read as this class, or null when the body is empty or JSON null.</param>
        /// <returns>The missing field names, in that order; empty when the body has them all.</returns>
        public static List<string> MissingFields(VesselReplacementFields? fields)
        {
            List<string> missing = new List<string>();
            if (fields == null || String.IsNullOrWhiteSpace(fields.Name)) missing.Add("Name");
            if (fields == null || String.IsNullOrWhiteSpace(fields.RepoUrl)) missing.Add("RepoUrl");
            if (fields != null && String.IsNullOrWhiteSpace(fields.DefaultBranch)) missing.Add("DefaultBranch");
            return missing;
        }

        /// <summary>
        /// The refusal message for a body that lacks required fields, or null when it has them all. The message
        /// names the missing fields and the read-modify-write that sends the whole vessel back.
        /// </summary>
        /// <param name="fields">The body read as this class, or null when the body is empty or JSON null.</param>
        /// <param name="surface">How the caller names the update, for example <c>PUT /api/v1/vessels/{id}</c>.</param>
        /// <returns>The message, or null.</returns>
        /// <exception cref="ArgumentNullException">The surface is null or empty.</exception>
        public static string? MissingFieldsMessage(VesselReplacementFields? fields, string surface)
        {
            if (String.IsNullOrEmpty(surface)) throw new ArgumentNullException(nameof(surface));
            List<string> missing = MissingFields(fields);
            if (missing.Count == 0) return null;
            return surface + " replaces the whole vessel, and the body is missing " + String.Join(", ", missing)
                + ". Read the vessel (GET /api/v1/vessels/{id}), change the fields you need (for example JudgeFindingThreshold),"
                + " and send the whole vessel back. Nothing was changed.";
        }

        #endregion
    }
}

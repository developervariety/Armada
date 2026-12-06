namespace Armada.Core.Models
{
    using System.Text.RegularExpressions;

    /// <summary>Opt-in platform-owned native resource admission; not an interpretation of shell output or flock.</summary>
    public sealed class ProfileResourceAdmissionDeclaration
    {
        /// <summary>Version1 is the supported Linux-native physical admission protocol.</summary>
        public int Version { get; set; } = 1;
        /// <summary>Stable abstract resource identifiers, shared by cooperating profiles in this tenant.</summary>
        public List<string> ResourceKeys { get; set; } = new();
        /// <summary>Bound on admission alone, independent of the unchanged execution budget.</summary>
        public int WaitTimeoutSeconds { get; set; } = 300;

        /// <summary>Validate and copy a declaration into deterministic acquisition order.</summary>
        public static ProfileResourceAdmissionDeclaration? Normalize(ProfileResourceAdmissionDeclaration? value)
        {
            if (value == null) return null;
            if (value.Version != 1 || value.ResourceKeys == null || value.ResourceKeys.Count < 1 || value.ResourceKeys.Count > 8
                || value.WaitTimeoutSeconds < 1 || value.WaitTimeoutSeconds > 1800
                || value.ResourceKeys.Any(k => k == null || !Regex.IsMatch(k, @"\A[A-Za-z0-9][A-Za-z0-9._:-]{0,95}\z"))
                || value.ResourceKeys.Distinct(StringComparer.Ordinal).Count() != value.ResourceKeys.Count)
                throw new ArgumentException("profile_admission_declaration_invalid: declare1-8 unique stable keys and a1-1800second bounded wait");
            return new ProfileResourceAdmissionDeclaration
            { ResourceKeys = value.ResourceKeys.OrderBy(k => k, StringComparer.Ordinal).ToList(), WaitTimeoutSeconds = value.WaitTimeoutSeconds };
        }
    }
}

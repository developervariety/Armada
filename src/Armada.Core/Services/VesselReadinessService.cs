namespace Armada.Core.Services
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// Computes vessel readiness and workflow preflight warnings for planning, dispatch, and checks.
    /// </summary>
    public class VesselReadinessService
    {
        /// <summary>
        /// Issue code for a push remote whose default branch differs in content from the bare repository's landed
        /// default branch. Reviewers who diff against the remote see that drift as foreign work.
        /// </summary>
        public const string BareRemoteContentDriftIssueCode = "bare_remote_content_drift";

        /// <summary>
        /// Issue code (Info) for a push remote whose default branch is a different commit with the same content as
        /// the landed default branch, which is normal when a merge queue writes its own merge to the remote.
        /// </summary>
        public const string BareRemoteSameContentIssueCode = "bare_remote_same_content";

        private static readonly Regex _TokenRegex = new Regex("^\\s*(?:\"([^\"]+)\"|'([^']+)'|([^\\s]+))", RegexOptions.Compiled);
        // Shell builtins are never PATH executables, so probing them as command dependencies
        // always fails. "exit", "return" and ":" matter in particular: a command segment such as
        // "echo failed; exit 1" splits on ';' on Unix, and without them the check is blocked with
        // a bogus "dependency 'exit' could not be found".
        private static readonly HashSet<string> _ShellBuiltins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cd", "echo", "set", "export", "unset", "shift", "eval", "exec", "source",
            "if", "elif", "then", "else", "fi", "while", "until", "do", "done", "call", "rem", "@echo",
            "true", "false", "type", "exit", "return", ":", "!", "{", "}",
            "esac", "trap", "wait", "local", "readonly", "declare", "ulimit", "umask", "shopt"
        };
        // A terminal builtin's remaining tokens are its arguments, not a program. "esac" closes a case statement
        // after ";;" and so appears as a segment of its own; "trap" takes a command string and a signal name.
        private static readonly HashSet<string> _TerminalShellBuiltins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "echo", "@echo", "rem", "true", "false", "type", "exit", "return", ":", "fi", "done", "esac", "}",
            "trap", "wait", "local", "readonly", "declare", "ulimit", "umask", "shopt"
        };
        // The header of a for, select or case construct is a variable name and a word list, not a
        // command, so no token in it names a program. Probing one reports the loop variable as a
        // missing dependency and blocks the check.
        private static readonly HashSet<string> _CompoundStatementHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "for", "select", "case"
        };
        private static readonly TimeSpan _VersionProbeTimeout = TimeSpan.FromSeconds(10);

        private static readonly Dictionary<string, string[]> _VersionProbeArgs = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "dotnet", new[] { "--version" } },
            { "node", new[] { "--version" } },
            { "npm", new[] { "--version" } },
            { "pnpm", new[] { "--version" } },
            { "yarn", new[] { "--version" } },
            { "python", new[] { "--version" } },
            { "docker", new[] { "--version" } },
            { "cargo", new[] { "--version" } },
            { "go", new[] { "version" } },
            { "java", new[] { "-version" } },
            { "mvn", new[] { "-v" } },
            { "gradle", new[] { "-v" } }
        };

        private readonly DatabaseDriver _Database;
        private readonly WorkflowProfileService _WorkflowProfiles;
        private readonly LoggingModule _Logging;

        /// <summary>Harbor route settings used to resolve explicit owned-checkout readiness.</summary>
        public HarborSettings? HarborSettings { get; set; }

        /// <summary>Owner-bound provider used for readiness checks on configured Harbor repositories.</summary>
        public HarborCheckoutService? HarborCheckouts { get; set; }

        /// <summary>
        /// Instantiate.
        /// </summary>
        public VesselReadinessService(DatabaseDriver database, WorkflowProfileService workflowProfiles, LoggingModule logging)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _WorkflowProfiles = workflowProfiles ?? throw new ArgumentNullException(nameof(workflowProfiles));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
        }

        /// <summary>
        /// Evaluate vessel readiness for general use or for a specific check run.
        /// </summary>
        public async Task<VesselReadinessResult> EvaluateAsync(
            AuthContext auth,
            Vessel vessel,
            string? explicitWorkflowProfileId = null,
            CheckRunTypeEnum? requestedCheckType = null,
            string? requestedEnvironmentName = null,
            bool includeWorkflowRequirements = true,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));

            VesselReadinessResult result = new VesselReadinessResult
            {
                VesselId = vessel.Id,
                RequestedCheckType = requestedCheckType,
                RequestedEnvironmentName = requestedEnvironmentName
            };

            bool checkSpecific = requestedCheckType.HasValue;

            HarborMissionRoute? ownedRoute = HarborMissionRouting.ResolveConfiguredForVessel(HarborSettings, vessel.Id);
            bool usesOwnedCheckout = ownedRoute?.CheckoutMode == HarborCheckoutModeEnum.HarborOwned;
            bool remoteRepositoryAvailable = false;
            if (usesOwnedCheckout)
            {
                if (HarborSettings?.Enabled != true || HarborCheckouts == null || String.IsNullOrWhiteSpace(ownedRoute!.RepositoryGrantId))
                {
                    AddIssue(result, "harbor_owned_readiness_unavailable", ReadinessSeverityEnum.Error,
                        "Harbor repository unavailable", "The configured Harbor-owned route has no active checkout service or repository grant.", ownedRoute.RunnerId);
                }
                else
                {
                    try
                    {
                        Armada.Core.Harbor.HarborWorkspaceOperationResult observation = await HarborCheckouts.InspectRepositoryAsync(
                            vessel, ownedRoute.RunnerId, ownedRoute.RepositoryGrantId!, vessel.DefaultBranch ?? "HEAD", token).ConfigureAwait(false);
                        remoteRepositoryAvailable = observation.Accepted;
                        if (remoteRepositoryAvailable)
                        {
                            result.CurrentBranch = observation.BranchName;
                            result.CommitsAhead = null;
                            result.CommitsBehind = null;
                        }
                    }
                    catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
                    {
                        AddIssue(result, "harbor_owned_readiness_failed", ReadinessSeverityEnum.Error,
                            "Harbor repository unavailable", "The configured Harbor runner could not verify this repository.", ownedRoute.RunnerId);
                    }
                }
            }

            bool hasWorkingDirectory = usesOwnedCheckout
                ? remoteRepositoryAvailable
                : !String.IsNullOrWhiteSpace(vessel.WorkingDirectory) && Directory.Exists(vessel.WorkingDirectory);
            result.HasWorkingDirectory = hasWorkingDirectory;
            if (usesOwnedCheckout && !remoteRepositoryAvailable)
            {
                // The explicit route is held above; never probe or use an Admiral-local directory as fallback.
            }
            else if (!usesOwnedCheckout && !hasWorkingDirectory)
            {
                AddIssue(
                    result,
                    "working_directory_missing",
                    checkSpecific ? ReadinessSeverityEnum.Error : ReadinessSeverityEnum.Warning,
                    "Working directory unavailable",
                    "This vessel does not have a configured working directory that exists on disk.",
                    vessel.WorkingDirectory);
            }
            else if (!usesOwnedCheckout && !LooksLikeGitWorkingTree(vessel.WorkingDirectory!))
            {
                AddIssue(
                    result,
                    "working_directory_not_git",
                    ReadinessSeverityEnum.Warning,
                    "Working directory is not a Git checkout",
                    "The configured working directory exists, but it does not appear to be a Git working tree.",
                    vessel.WorkingDirectory);
            }
            else if (!usesOwnedCheckout)
            {
                await PopulateRepositoryStateAsync(result, vessel.WorkingDirectory!, vessel.DefaultBranch).ConfigureAwait(false);
                result.ToolchainProbes = DetectToolchains(vessel.WorkingDirectory!);
                result.DetectedToolchains = result.ToolchainProbes
                    .Where(probe => probe.Available)
                    .Select(probe => probe.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (VesselToolchainProbe probe in result.ToolchainProbes.Where(item => item.Expected && !item.Available))
                {
                    AddIssue(
                        result,
                        "expected_toolchain_missing",
                        ReadinessSeverityEnum.Warning,
                        "Expected toolchain missing",
                        "The repository appears to expect the '" + probe.Name + "' toolchain, but Armada could not find it on the host.",
                        probe.Evidence ?? probe.Name);
                }
            }

            bool bareRepoExists = !usesOwnedCheckout && !String.IsNullOrWhiteSpace(vessel.LocalPath) && Directory.Exists(vessel.LocalPath);
            bool hasRepoUrl = !String.IsNullOrWhiteSpace(vessel.RepoUrl);
            bool hasUsableWorkingDirectory = usesOwnedCheckout ? remoteRepositoryAvailable
                : !String.IsNullOrWhiteSpace(vessel.WorkingDirectory) && Directory.Exists(vessel.WorkingDirectory);
            result.HasRepositoryContext = remoteRepositoryAvailable || bareRepoExists || hasRepoUrl;
            if (!usesOwnedCheckout && !bareRepoExists && !hasRepoUrl)
            {
                AddIssue(
                    result,
                    "repository_context_missing",
                    (checkSpecific && !hasUsableWorkingDirectory) ? ReadinessSeverityEnum.Error : ReadinessSeverityEnum.Warning,
                    "Repository context unavailable",
                    "Armada has neither a usable bare repository path nor a RepoUrl from which it can recover one.",
                    vessel.LocalPath);
            }
            else if (!usesOwnedCheckout && !bareRepoExists && hasRepoUrl)
            {
                AddIssue(
                    result,
                    "repository_clone_missing",
                    ReadinessSeverityEnum.Warning,
                    "Bare repository will need to be reprovisioned",
                    "The configured bare repository path does not exist. Armada can usually recover it from RepoUrl on the next dock provisioning run.",
                    vessel.LocalPath);
            }

            if (bareRepoExists && !String.IsNullOrWhiteSpace(vessel.DefaultBranch))
                await ProbeBareRemoteDivergenceAsync(result, vessel, vessel.LocalPath!, vessel.DefaultBranch!).ConfigureAwait(false);

            if (String.IsNullOrWhiteSpace(vessel.DefaultBranch))
            {
                AddIssue(
                    result,
                    "default_branch_missing",
                    ReadinessSeverityEnum.Warning,
                    "Default branch missing",
                    "This vessel does not declare a default branch. Armada will fall back to main in some flows, but that may be incorrect.",
                    null);
            }

            if (!includeWorkflowRequirements)
            {
                FinalizeResult(result);
                return result;
            }

            WorkflowProfile? profile = await _WorkflowProfiles.ResolveForVesselAsync(auth, vessel, explicitWorkflowProfileId, token).ConfigureAwait(false);
            if (profile == null)
            {
                AddIssue(
                    result,
                    "workflow_profile_missing",
                    checkSpecific ? ReadinessSeverityEnum.Error : ReadinessSeverityEnum.Warning,
                    "Workflow profile not resolved",
                    checkSpecific
                        ? "No active workflow profile could be resolved for the requested vessel and check."
                        : "No active workflow profile is currently resolved for this vessel.",
                    explicitWorkflowProfileId);

                FinalizeResult(result);
                return result;
            }

            result.WorkflowProfileId = profile.Id;
            result.WorkflowProfileName = profile.Name;
            result.WorkflowProfileScope = profile.Scope;
            result.DeploymentEnvironments = profile.Environments
                .Where(environment => !String.IsNullOrWhiteSpace(environment.EnvironmentName))
                .Select(environment => environment.EnvironmentName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            result.DeploymentMetadata = BuildDeploymentMetadata(profile);

            if (usesOwnedCheckout && !HarborCommandEnvironmentPolicy.IsSupported(profile.EnvironmentVariables))
            {
                AddIssue(result, "harbor_owned_environment_unsupported", ReadinessSeverityEnum.Error,
                    "Harbor command environment unavailable", "This workflow profile requires per-run environment values that the Harbor command contract does not send.", profile.Name);
            }

            WorkflowProfileValidationResult validation = await _WorkflowProfiles.ValidateAsync(profile, token).ConfigureAwait(false);
            result.AvailableCheckTypes = validation.AvailableCheckTypes ?? new List<string>();

            foreach (string warning in validation.Warnings)
            {
                AddIssue(result, "workflow_profile_warning", ReadinessSeverityEnum.Warning, "Workflow profile warning", warning, profile.Name);
            }

            foreach (string error in validation.Errors)
            {
                AddIssue(
                    result,
                    "workflow_profile_invalid",
                    checkSpecific ? ReadinessSeverityEnum.Error : ReadinessSeverityEnum.Warning,
                    "Workflow profile validation failed",
                    error,
                    profile.Name);
            }

            foreach (WorkflowInputReference input in FilterRelevantInputs(profile.RequiredInputs, requestedCheckType, requestedEnvironmentName))
            {
                InputReferenceResolutionResult inputResolution = ResolveInputReference(input);
                if (inputResolution.Exists)
                    continue;

                AddIssue(
                    result,
                    "required_input_missing",
                    checkSpecific ? ReadinessSeverityEnum.Error : ReadinessSeverityEnum.Warning,
                    "Required input missing",
                    BuildInputReferenceMessage(input, inputResolution.Message),
                    FormatInputReferenceDisplay(input));
            }

            Dictionary<string, bool> commandProbeCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            if (checkSpecific)
            {
                CheckRunTypeEnum checkType = requestedCheckType!.Value;
                if (RequiresEnvironment(checkType) && String.IsNullOrWhiteSpace(requestedEnvironmentName))
                {
                    AddIssue(
                        result,
                        "environment_required",
                        ReadinessSeverityEnum.Error,
                        "Environment required",
                        "This check type requires an environment name.",
                        checkType.ToString());
                }

                string? command = _WorkflowProfiles.ResolveCommand(profile, checkType, requestedEnvironmentName);
                if (String.IsNullOrWhiteSpace(command))
                {
                    AddIssue(
                        result,
                        "check_command_missing",
                        ReadinessSeverityEnum.Error,
                        "Requested check is not configured",
                        "No command is configured for " + checkType + ".",
                        checkType.ToString());
                }
                else if (RequiresEnvironment(checkType) && !String.IsNullOrWhiteSpace(requestedEnvironmentName)
                    && !EnvironmentExists(profile, requestedEnvironmentName))
                {
                    AddIssue(
                        result,
                        "environment_not_configured",
                        ReadinessSeverityEnum.Error,
                        "Environment is not configured",
                        "No environment named '" + requestedEnvironmentName + "' exists in the resolved workflow profile.",
                        requestedEnvironmentName);
                }
                else
                {
                    foreach (string missingDependency in ProbeMissingCommandDependencies(command, vessel.WorkingDirectory, commandProbeCache))
                    {
                        AddIssue(
                            result,
                            "command_dependency_missing",
                            ReadinessSeverityEnum.Error,
                            "Command dependency missing",
                            "The command dependency '" + missingDependency + "' could not be found.",
                            command);
                    }
                }
            }
            else
            {
                foreach (string command in EnumerateConfiguredCommands(profile))
                {
                    foreach (string missingDependency in ProbeMissingCommandDependencies(command, vessel.WorkingDirectory, commandProbeCache))
                    {
                        AddIssue(
                            result,
                            "command_dependency_missing",
                            ReadinessSeverityEnum.Warning,
                            "Command dependency missing",
                            "The command dependency '" + missingDependency + "' could not be found.",
                            command);
                    }
                }
            }

            PopulateChecklist(result, vessel, profile);
            FinalizeResult(result);
            return result;
        }

        private static bool RequiresEnvironment(CheckRunTypeEnum type)
        {
            return type == CheckRunTypeEnum.Deploy
                || type == CheckRunTypeEnum.Rollback
                || type == CheckRunTypeEnum.SmokeTest
                || type == CheckRunTypeEnum.HealthCheck
                || type == CheckRunTypeEnum.DeploymentVerification
                || type == CheckRunTypeEnum.RollbackVerification;
        }

        private static void FinalizeResult(VesselReadinessResult result)
        {
            result.SetupChecklistTotalCount = result.SetupChecklist.Count;
            result.SetupChecklistSatisfiedCount = result.SetupChecklist.Count(item => item.IsSatisfied);
            result.ErrorCount = result.Issues.Count(issue => issue.Severity == ReadinessSeverityEnum.Error);
            result.WarningCount = result.Issues.Count(issue => issue.Severity == ReadinessSeverityEnum.Warning);
            result.IsReady = result.ErrorCount == 0;
        }

        private static void PopulateChecklist(VesselReadinessResult result, Vessel vessel, WorkflowProfile? profile)
        {
            string vesselRoute = "/vessels/" + vessel.Id;
            string vesselEditRoute = vesselRoute + "?edit=1";
            string createWorkflowProfileRoute = "/workflow-profiles/new?scope=Vessel&vesselId=" + Uri.EscapeDataString(vessel.Id);
            string workflowProfileRoute = !String.IsNullOrWhiteSpace(result.WorkflowProfileId)
                ? "/workflow-profiles/" + result.WorkflowProfileId
                : createWorkflowProfileRoute;
            bool requiredInputsSatisfied = !result.Issues.Any(issue =>
                String.Equals(issue.Code, "required_input_missing", StringComparison.OrdinalIgnoreCase));
            bool workflowValidationSatisfied = !result.Issues.Any(issue =>
                String.Equals(issue.Code, "workflow_profile_invalid", StringComparison.OrdinalIgnoreCase));
            bool deploymentWorkflowSatisfied = result.DeploymentMetadata.EnvironmentCount > 0
                && result.DeploymentMetadata.HasDeployCommand
                && (result.DeploymentMetadata.HasHealthCheckCommand
                    || result.DeploymentMetadata.HasSmokeTestCommand
                    || result.DeploymentMetadata.HasDeploymentVerificationCommand);
            bool expectedToolchainsSatisfied = result.ToolchainProbes
                .Where(item => item.Expected)
                .All(item => item.Available);
            bool branchPolicySatisfied = !String.IsNullOrWhiteSpace(vessel.DefaultBranch)
                && (!vessel.RequirePullRequestForProtectedBranches
                    || (vessel.ProtectedBranchPatterns?.Count ?? 0) > 0)
                && (!vessel.RequireMergeQueueForReleaseBranches
                    || !String.IsNullOrWhiteSpace(vessel.ReleaseBranchPrefix));

            result.SetupChecklist = new List<VesselSetupChecklistItem>
            {
                new VesselSetupChecklistItem
                {
                    Code = "working_directory",
                    Severity = ReadinessSeverityEnum.Error,
                    Title = "Working directory",
                    Message = "Configure a valid working directory so Armada can inspect and execute local workflows.",
                    IsSatisfied = result.HasWorkingDirectory,
                    ActionLabel = "Edit vessel",
                    ActionRoute = vesselEditRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "repository_context",
                    Severity = ReadinessSeverityEnum.Error,
                    Title = "Repository context",
                    Message = "Ensure the vessel has either a usable bare repository path or a RepoUrl Armada can recover from.",
                    IsSatisfied = result.HasRepositoryContext,
                    ActionLabel = "Edit vessel",
                    ActionRoute = vesselEditRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "default_branch",
                    Severity = ReadinessSeverityEnum.Warning,
                    Title = "Default branch",
                    Message = "Set the correct default branch for landing, merge-queue, and ahead/behind inspection.",
                    IsSatisfied = !String.IsNullOrWhiteSpace(vessel.DefaultBranch),
                    ActionLabel = "Edit vessel",
                    ActionRoute = vesselEditRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "toolchains",
                    Severity = ReadinessSeverityEnum.Warning,
                    Title = "Expected toolchains",
                    Message = "Install the toolchains this repository appears to need before you rely on build, test, or deploy workflows.",
                    IsSatisfied = expectedToolchainsSatisfied,
                    ActionLabel = "Open workspace",
                    ActionRoute = "/workspace/" + vessel.Id
                },
                new VesselSetupChecklistItem
                {
                    Code = "workflow_profile",
                    Severity = ReadinessSeverityEnum.Warning,
                    Title = "Workflow profile",
                    Message = "Attach or resolve a workflow profile so Armada can build, test, release, and deploy this vessel.",
                    IsSatisfied = !String.IsNullOrWhiteSpace(result.WorkflowProfileId),
                    ActionLabel = "Open profiles",
                    ActionRoute = workflowProfileRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "deployment_environments",
                    Severity = ReadinessSeverityEnum.Info,
                    Title = "Deployment environments",
                    Message = "Add named workflow environments if this vessel ships to multiple targets.",
                    IsSatisfied = profile != null && result.DeploymentEnvironments.Count > 0,
                    ActionLabel = "Open profiles",
                    ActionRoute = workflowProfileRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "workflow_profile_valid",
                    Severity = ReadinessSeverityEnum.Warning,
                    Title = "Workflow validation",
                    Message = "Resolve workflow-profile validation errors so Armada can trust the configured commands and inputs.",
                    IsSatisfied = profile != null && workflowValidationSatisfied,
                    ActionLabel = "Open profiles",
                    ActionRoute = workflowProfileRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "required_inputs",
                    Severity = ReadinessSeverityEnum.Warning,
                    Title = "Workflow inputs and secret providers",
                    Message = "Resolve all required environment variables, filesystem inputs, and provider-backed secret references before build or deploy workflows run.",
                    IsSatisfied = profile != null && requiredInputsSatisfied,
                    ActionLabel = "Open profiles",
                    ActionRoute = workflowProfileRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "branch_policy",
                    Severity = ReadinessSeverityEnum.Info,
                    Title = "Branch and landing policy",
                    Message = "Set protected-branch, release, and hotfix policy so Armada can predict landing behavior cleanly.",
                    IsSatisfied = branchPolicySatisfied,
                    ActionLabel = "Edit vessel",
                    ActionRoute = vesselEditRoute
                },
                new VesselSetupChecklistItem
                {
                    Code = "deploy_workflow",
                    Severity = ReadinessSeverityEnum.Info,
                    Title = "Deploy and verify workflow",
                    Message = "Define deploy plus smoke, health, or deployment-verification coverage so Armada can guide end-to-end shipping checks.",
                    IsSatisfied = profile != null && deploymentWorkflowSatisfied,
                    ActionLabel = "Open profiles",
                    ActionRoute = workflowProfileRoute
                }
            };
        }

        private static void AddIssue(
            VesselReadinessResult result,
            string code,
            ReadinessSeverityEnum severity,
            string title,
            string message,
            string? relatedValue)
        {
            result.Issues.Add(new VesselReadinessIssue
            {
                Code = code,
                Severity = severity,
                Title = title,
                Message = message,
                RelatedValue = relatedValue
            });
        }

        private static bool LooksLikeGitWorkingTree(string workingDirectory)
        {
            if (String.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
                return false;

            return Directory.Exists(Path.Combine(workingDirectory, ".git"))
                || File.Exists(Path.Combine(workingDirectory, ".git"));
        }

        private static List<WorkflowInputReference> FilterRelevantInputs(
            List<WorkflowInputReference>? inputs,
            CheckRunTypeEnum? requestedCheckType,
            string? requestedEnvironmentName)
        {
            if (inputs == null || inputs.Count == 0)
                return new List<WorkflowInputReference>();

            if (!requestedCheckType.HasValue)
                return inputs;

            if (RequiresEnvironment(requestedCheckType.Value))
            {
                return inputs
                    .Where(input => String.IsNullOrWhiteSpace(input.EnvironmentName)
                        || String.Equals(input.EnvironmentName, requestedEnvironmentName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return inputs
                .Where(input => String.IsNullOrWhiteSpace(input.EnvironmentName))
                .ToList();
        }

        private static InputReferenceResolutionResult ResolveInputReference(WorkflowInputReference input)
        {
            return input.Provider switch
            {
                WorkflowInputReferenceProviderEnum.EnvironmentVariable => ResolveEnvironmentVariableInput(input),
                WorkflowInputReferenceProviderEnum.FilePath => ResolveFileInput(input),
                WorkflowInputReferenceProviderEnum.DirectoryPath => ResolveDirectoryInput(input),
                WorkflowInputReferenceProviderEnum.AwsSecretsManager => ResolveAwsSecretInput(input),
                WorkflowInputReferenceProviderEnum.AzureKeyVaultSecret => ResolveAzureKeyVaultInput(input),
                WorkflowInputReferenceProviderEnum.HashiCorpVault => ResolveHashiCorpVaultInput(input),
                WorkflowInputReferenceProviderEnum.OnePassword => ResolveOnePasswordInput(input),
                _ => new InputReferenceResolutionResult
                {
                    Exists = false,
                    Message = "Required input '" + input.Key + "' uses an unknown provider."
                }
            };
        }

        private static bool EnvironmentExists(WorkflowProfile profile, string environmentName)
        {
            return profile.Environments.Any(environment =>
                String.Equals(environment.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase));
        }

        private static string BuildInputReferenceMessage(WorkflowInputReference input, string? providerMessage)
        {
            string scopedPrefix = !String.IsNullOrWhiteSpace(input.EnvironmentName)
                ? "For environment '" + input.EnvironmentName + "', "
                : String.Empty;

            if (!String.IsNullOrWhiteSpace(providerMessage))
                return scopedPrefix + providerMessage;

            return scopedPrefix + (input.Provider switch
            {
                WorkflowInputReferenceProviderEnum.EnvironmentVariable => "Environment variable '" + input.Key + "' is not set for the Armada process.",
                WorkflowInputReferenceProviderEnum.FilePath => "File path '" + input.Key + "' does not exist.",
                WorkflowInputReferenceProviderEnum.DirectoryPath => "Directory path '" + input.Key + "' does not exist.",
                _ => "Required input '" + input.Key + "' could not be resolved."
            });
        }

        private static string FormatInputReferenceDisplay(WorkflowInputReference input)
        {
            string providerPrefix = input.Provider switch
            {
                WorkflowInputReferenceProviderEnum.EnvironmentVariable => "env",
                WorkflowInputReferenceProviderEnum.FilePath => "file",
                WorkflowInputReferenceProviderEnum.DirectoryPath => "dir",
                WorkflowInputReferenceProviderEnum.AwsSecretsManager => "aws-sm",
                WorkflowInputReferenceProviderEnum.AzureKeyVaultSecret => "azure-kv",
                WorkflowInputReferenceProviderEnum.HashiCorpVault => "vault",
                WorkflowInputReferenceProviderEnum.OnePassword => "1password",
                _ => "input"
            };

            string display = providerPrefix + ":" + input.Key;
            if (!String.IsNullOrWhiteSpace(input.EnvironmentName))
                display += " [" + input.EnvironmentName + "]";
            return display;
        }

        private static List<string> EnumerateConfiguredCommands(WorkflowProfile profile)
        {
            List<string> commands = new List<string>();

            AddIfPresent(commands, profile.LintCommand);
            AddIfPresent(commands, profile.BuildCommand);
            AddIfPresent(commands, profile.UnitTestCommand);
            AddIfPresent(commands, profile.IntegrationTestCommand);
            AddIfPresent(commands, profile.E2ETestCommand);
            AddIfPresent(commands, profile.MigrationCommand);
            AddIfPresent(commands, profile.SecurityScanCommand);
            AddIfPresent(commands, profile.PerformanceCommand);
            AddIfPresent(commands, profile.PackageCommand);
            AddIfPresent(commands, profile.DeploymentVerificationCommand);
            AddIfPresent(commands, profile.RollbackVerificationCommand);
            AddIfPresent(commands, profile.PublishArtifactCommand);
            AddIfPresent(commands, profile.ReleaseVersioningCommand);
            AddIfPresent(commands, profile.ChangelogGenerationCommand);

            foreach (WorkflowEnvironmentProfile environment in profile.Environments ?? new List<WorkflowEnvironmentProfile>())
            {
                AddIfPresent(commands, environment.DeployCommand);
                AddIfPresent(commands, environment.RollbackCommand);
                AddIfPresent(commands, environment.SmokeTestCommand);
                AddIfPresent(commands, environment.HealthCheckCommand);
                AddIfPresent(commands, environment.DeploymentVerificationCommand);
                AddIfPresent(commands, environment.RollbackVerificationCommand);
            }

            return commands.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void AddIfPresent(List<string> commands, string? command)
        {
            if (!String.IsNullOrWhiteSpace(command))
                commands.Add(command.Trim());
        }

        private static IEnumerable<string> ProbeMissingCommandDependencies(
            string command,
            string? workingDirectory,
            IDictionary<string, bool> commandProbeCache)
        {
            foreach (string dependency in ExtractPrimaryDependencies(command))
            {
                string cacheKey = dependency;
                if (!commandProbeCache.TryGetValue(cacheKey, out bool available))
                {
                    available = IsDependencyAvailable(dependency, workingDirectory);
                    commandProbeCache[cacheKey] = available;
                }

                if (!available)
                    yield return dependency;
            }
        }

        internal static IEnumerable<string> ExtractPrimaryDependencies(string command)
        {
            if (String.IsNullOrWhiteSpace(command))
                yield break;

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string segment in SplitCommandSegments(command))
            {
                string? dependency = ExtractDependencyFromSegment(segment);
                if (String.IsNullOrWhiteSpace(dependency)) continue;
                if (seen.Add(dependency))
                    yield return dependency;
            }
        }

        /// <summary>
        /// Split a command into the segments a shell runs one after another: at <c>&amp;&amp;</c>,
        /// <c>||</c>, <c>;</c> and line breaks outside double quotes. Text inside double quotes is an
        /// argument, never a command, so a separator there does not start a segment. Single quotes are
        /// not treated as quoting, so the steps of a <c>bash -c '...'</c> body are still probed.
        /// </summary>
        private static List<string> SplitCommandSegments(string command)
        {
            List<string> segments = new List<string>();
            StringBuilder current = new StringBuilder();
            bool inDouble = false;
            for (int i = 0; i < command.Length; i++)
            {
                char ch = command[i];
                if (ch == '\\' && inDouble && i + 1 < command.Length)
                {
                    current.Append(ch).Append(command[i + 1]);
                    i++;
                    continue;
                }

                if (ch == '"') inDouble = !inDouble;

                if (!inDouble)
                {
                    int separatorLength = 0;
                    if (ch == ';' || ch == '\n') separatorLength = 1;
                    else if (ch == '\r' && i + 1 < command.Length && command[i + 1] == '\n') separatorLength = 2;
                    else if ((ch == '&' || ch == '|') && i + 1 < command.Length && command[i + 1] == ch) separatorLength = 2;

                    if (separatorLength > 0)
                    {
                        segments.Add(current.ToString().Trim());
                        current.Clear();
                        i += separatorLength - 1;
                        continue;
                    }
                }

                current.Append(ch);
            }

            segments.Add(current.ToString().Trim());
            return segments;
        }

        private static string? ExtractDependencyFromSegment(string segment)
        {
            string remaining = segment?.Trim() ?? String.Empty;
            if (String.IsNullOrWhiteSpace(remaining))
                return null;

            int safetyCounter = 0;
            while (!String.IsNullOrWhiteSpace(remaining) && safetyCounter < 8)
            {
                safetyCounter++;
                Match tokenMatch = _TokenRegex.Match(remaining);
                if (!tokenMatch.Success) return null;

                string token = tokenMatch.Groups[1].Success
                    ? tokenMatch.Groups[1].Value
                    : tokenMatch.Groups[2].Success
                        ? tokenMatch.Groups[2].Value
                        : tokenMatch.Groups[3].Value;

                if (String.IsNullOrWhiteSpace(token))
                    return null;

                // A command named by a shell variable is resolved at run time, so its value is not
                // knowable here; probing the literal "$name" always reports a missing dependency.
                if (token.StartsWith("$", StringComparison.Ordinal))
                    return null;

                if (_CompoundStatementHeaders.Contains(token))
                    return null;

                if (LooksLikeEnvironmentAssignment(token))
                {
                    remaining = remaining.Substring(tokenMatch.Length).TrimStart();
                    continue;
                }

                if (_ShellBuiltins.Contains(token))
                {
                    if (_TerminalShellBuiltins.Contains(token))
                        return null;

                    remaining = remaining.Substring(tokenMatch.Length).TrimStart();
                    continue;
                }

                return token;
            }

            return null;
        }

        private static bool LooksLikeEnvironmentAssignment(string token)
        {
            // Only the name decides: a shell assignment is NAME=value with a name of letters, digits
            // and underscores that does not start with a digit. The value may be a path.
            int separatorIndex = token.IndexOf('=');
            if (separatorIndex <= 0) return false;

            string variableName = token.Substring(0, separatorIndex);
            if (Char.IsDigit(variableName[0])) return false;
            return variableName.All(ch => Char.IsLetterOrDigit(ch) || ch == '_');
        }

        private static bool IsDependencyAvailable(string dependency, string? workingDirectory)
        {
            if (String.IsNullOrWhiteSpace(dependency)) return true;

            if (dependency.Contains(Path.DirectorySeparatorChar) || dependency.Contains(Path.AltDirectorySeparatorChar) || dependency.StartsWith("."))
            {
                if (String.IsNullOrWhiteSpace(workingDirectory))
                    return false;

                try
                {
                    string candidate = Path.IsPathRooted(dependency)
                        ? dependency
                        : Path.GetFullPath(Path.Combine(workingDirectory, dependency));
                    return File.Exists(candidate) || Directory.Exists(candidate);
                }
                catch
                {
                    return false;
                }
            }

            return RuntimeDetectionService.IsCommandAvailable(dependency);
        }

        private async Task PopulateRepositoryStateAsync(VesselReadinessResult result, string workingDirectory, string? defaultBranch)
        {
            try
            {
                string currentBranch = (await RunGitCommandAsync(workingDirectory, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                result.CurrentBranch = String.Equals(currentBranch, "HEAD", StringComparison.OrdinalIgnoreCase) ? null : currentBranch;
                result.IsDetachedHead = String.Equals(currentBranch, "HEAD", StringComparison.OrdinalIgnoreCase);
                if (result.IsDetachedHead == true)
                {
                    AddIssue(
                        result,
                        "detached_head",
                        ReadinessSeverityEnum.Warning,
                        "Repository is in detached HEAD state",
                        "This working directory is not currently checked out to a named branch.",
                        null);
                }
            }
            catch (Exception ex)
            {
                _Logging.Debug("[VesselReadinessService] current branch probe failed: " + ex.Message);
            }

            try
            {
                string statusOutput = await RunGitCommandAsync(workingDirectory, "status", "--porcelain").ConfigureAwait(false);
                result.HasUncommittedChanges = !String.IsNullOrWhiteSpace(statusOutput);
                if (result.HasUncommittedChanges == true)
                {
                    AddIssue(
                        result,
                        "working_tree_dirty",
                        ReadinessSeverityEnum.Warning,
                        "Working tree is dirty",
                        "The working directory has uncommitted changes that may interfere with build, test, or landing workflows.",
                        null);
                }
            }
            catch (Exception ex)
            {
                _Logging.Debug("[VesselReadinessService] working tree probe failed: " + ex.Message);
            }

            if (String.IsNullOrWhiteSpace(defaultBranch))
                return;

            try
            {
                try
                {
                    await RunGitCommandAsync(workingDirectory, "fetch", "origin", "--quiet").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Ahead/behind still reads the last fetched remote refs; say why they may be stale.
                    _Logging.Debug("[VesselReadinessService] fetch before ahead/behind failed: " + ex.Message);
                }

                string aheadOutput = await RunGitCommandAsync(workingDirectory, "rev-list", "--count", "origin/" + defaultBranch + "..HEAD").ConfigureAwait(false);
                string behindOutput = await RunGitCommandAsync(workingDirectory, "rev-list", "--count", "HEAD..origin/" + defaultBranch).ConfigureAwait(false);

                if (Int32.TryParse(aheadOutput.Trim(), out int ahead))
                    result.CommitsAhead = ahead;
                if (Int32.TryParse(behindOutput.Trim(), out int behind))
                    result.CommitsBehind = behind;
            }
            catch (Exception ex)
            {
                _Logging.Debug("[VesselReadinessService] ahead/behind probe failed: " + ex.Message);
            }
        }

        private static List<VesselToolchainProbe> DetectToolchains(string workingDirectory)
        {
            List<VesselToolchainProbe> results = new List<VesselToolchainProbe>();

            AddToolchainProbeIfExpected(
                results,
                "dotnet",
                File.Exists(Path.Combine(workingDirectory, "global.json"))
                    ? "global.json"
                    : Directory.EnumerateFiles(workingDirectory, "*.sln", SearchOption.TopDirectoryOnly).FirstOrDefault()
                        ?? Directory.EnumerateFiles(workingDirectory, "*.csproj", SearchOption.AllDirectories).FirstOrDefault());

            AddToolchainProbeIfExpected(
                results,
                "node",
                File.Exists(Path.Combine(workingDirectory, "package.json")) ? "package.json" : null);
            AddToolchainProbeIfExpected(
                results,
                "npm",
                File.Exists(Path.Combine(workingDirectory, "package.json")) ? "package.json" : null);
            AddToolchainProbeIfExpected(
                results,
                "pnpm",
                File.Exists(Path.Combine(workingDirectory, "pnpm-lock.yaml")) ? "pnpm-lock.yaml" : null);
            AddToolchainProbeIfExpected(
                results,
                "yarn",
                File.Exists(Path.Combine(workingDirectory, "yarn.lock")) ? "yarn.lock" : null);
            AddToolchainProbeIfExpected(
                results,
                "python",
                File.Exists(Path.Combine(workingDirectory, "pyproject.toml"))
                    ? "pyproject.toml"
                    : File.Exists(Path.Combine(workingDirectory, "requirements.txt")) ? "requirements.txt" : null);
            AddToolchainProbeIfExpected(
                results,
                "docker",
                File.Exists(Path.Combine(workingDirectory, "Dockerfile")) ? "Dockerfile" : null);
            AddToolchainProbeIfExpected(
                results,
                "cargo",
                File.Exists(Path.Combine(workingDirectory, "Cargo.toml")) ? "Cargo.toml" : null);
            AddToolchainProbeIfExpected(
                results,
                "go",
                File.Exists(Path.Combine(workingDirectory, "go.mod")) ? "go.mod" : null);
            AddToolchainProbeIfExpected(
                results,
                "java",
                File.Exists(Path.Combine(workingDirectory, "pom.xml"))
                    ? "pom.xml"
                    : File.Exists(Path.Combine(workingDirectory, "build.gradle")) ? "build.gradle" : null);
            AddToolchainProbeIfExpected(
                results,
                File.Exists(Path.Combine(workingDirectory, "pom.xml")) ? "mvn" : "gradle",
                File.Exists(Path.Combine(workingDirectory, "pom.xml"))
                    ? "pom.xml"
                    : File.Exists(Path.Combine(workingDirectory, "build.gradle")) ? "build.gradle" : null);

            return results
                .OrderBy(probe => probe.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void AddToolchainProbeIfExpected(List<VesselToolchainProbe> probes, string toolchainName, string? evidence)
        {
            if (String.IsNullOrWhiteSpace(evidence))
                return;

            VesselToolchainProbe probe = new VesselToolchainProbe
            {
                Name = toolchainName,
                Expected = true,
                Evidence = evidence,
                Available = RuntimeDetectionService.IsCommandAvailable(toolchainName),
                Version = null
            };

            if (probe.Available)
            {
                probe.Version = TryReadCommandVersion(toolchainName);
            }

            probes.Add(probe);
        }

        private static string? TryReadCommandVersion(string command)
        {
            if (!_VersionProbeArgs.TryGetValue(command, out string[]? args))
                return null;

            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo(command);
                foreach (string arg in args)
                {
                    startInfo.ArgumentList.Add(arg);
                }

                // A version probe prints one line; 64 KiB and ten seconds are far above any real toolchain.
                BoundedProcessRequest request = new BoundedProcessRequest(startInfo, _VersionProbeTimeout)
                {
                    OutputLimitBytes = 64 * 1024
                };
                BoundedProcessResult result = BoundedProcessRunner.RunAsync(request).GetAwaiter().GetResult();
                if (result.TimedOut) return null;
                string stdout = result.StandardOutput;
                string stderr = result.StandardError;

                string output = String.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
                string line = output
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(item => item.Trim())
                    .FirstOrDefault(item => !String.IsNullOrWhiteSpace(item))
                    ?? String.Empty;
                return String.IsNullOrWhiteSpace(line) ? null : line;
            }
            catch
            {
                return null;
            }
        }

        private static InputReferenceResolutionResult ResolveEnvironmentVariableInput(WorkflowInputReference input)
        {
            bool exists = !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(input.Key));
            return new InputReferenceResolutionResult
            {
                Exists = exists,
                Message = exists ? null : "Environment variable '" + input.Key + "' is not set for the Armada process."
            };
        }

        private static InputReferenceResolutionResult ResolveFileInput(WorkflowInputReference input)
        {
            bool exists = File.Exists(input.Key);
            return new InputReferenceResolutionResult
            {
                Exists = exists,
                Message = exists ? null : "File path '" + input.Key + "' does not exist."
            };
        }

        private static InputReferenceResolutionResult ResolveDirectoryInput(WorkflowInputReference input)
        {
            bool exists = Directory.Exists(input.Key);
            return new InputReferenceResolutionResult
            {
                Exists = exists,
                Message = exists ? null : "Directory path '" + input.Key + "' does not exist."
            };
        }

        private static InputReferenceResolutionResult ResolveAwsSecretInput(WorkflowInputReference input)
        {
            bool hasRegion = HasAnyEnvironmentValue("AWS_REGION", "AWS_DEFAULT_REGION");
            bool hasProfile = HasAnyEnvironmentValue("AWS_PROFILE");
            bool hasKeyPair = !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID"))
                && (!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY"))
                    || !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN")));

            if (hasRegion && (hasProfile || hasKeyPair))
            {
                return new InputReferenceResolutionResult
                {
                    Exists = true
                };
            }

            return new InputReferenceResolutionResult
            {
                Exists = false,
                Message = "AWS Secrets Manager reference '" + input.Key + "' is configured, but the host is missing AWS region or credentials."
            };
        }

        private static InputReferenceResolutionResult ResolveAzureKeyVaultInput(WorkflowInputReference input)
        {
            bool hasTenant = HasAnyEnvironmentValue("AZURE_TENANT_ID");
            bool hasClient = HasAnyEnvironmentValue("AZURE_CLIENT_ID");
            bool hasCredential = HasAnyEnvironmentValue(
                "AZURE_CLIENT_SECRET",
                "AZURE_FEDERATED_TOKEN_FILE",
                "AZURE_CLIENT_CERTIFICATE_PATH");

            if (hasTenant && hasClient && hasCredential)
            {
                return new InputReferenceResolutionResult
                {
                    Exists = true
                };
            }

            return new InputReferenceResolutionResult
            {
                Exists = false,
                Message = "Azure Key Vault reference '" + input.Key + "' is configured, but the host is missing Azure service-principal or federated credentials."
            };
        }

        private static InputReferenceResolutionResult ResolveHashiCorpVaultInput(WorkflowInputReference input)
        {
            bool hasAddress = HasAnyEnvironmentValue("VAULT_ADDR");
            bool hasToken = HasAnyEnvironmentValue("VAULT_TOKEN");
            bool hasAppRole = HasAnyEnvironmentValue("VAULT_ROLE_ID") && HasAnyEnvironmentValue("VAULT_SECRET_ID");

            if (hasAddress && (hasToken || hasAppRole))
            {
                return new InputReferenceResolutionResult
                {
                    Exists = true
                };
            }

            return new InputReferenceResolutionResult
            {
                Exists = false,
                Message = "HashiCorp Vault reference '" + input.Key + "' is configured, but the host is missing Vault address or authentication settings."
            };
        }

        private static InputReferenceResolutionResult ResolveOnePasswordInput(WorkflowInputReference input)
        {
            bool hasServiceAccount = HasAnyEnvironmentValue("OP_SERVICE_ACCOUNT_TOKEN");
            bool hasConnect = HasAnyEnvironmentValue("OP_CONNECT_HOST") && HasAnyEnvironmentValue("OP_CONNECT_TOKEN");
            bool hasSession = false;
            IDictionary variables = Environment.GetEnvironmentVariables();
            foreach (object key in variables.Keys)
            {
                string keyString = key?.ToString() ?? String.Empty;
                if (keyString.StartsWith("OP_SESSION_", StringComparison.OrdinalIgnoreCase)
                    && !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(keyString)))
                {
                    hasSession = true;
                    break;
                }
            }

            if (hasServiceAccount || hasConnect || hasSession)
            {
                return new InputReferenceResolutionResult
                {
                    Exists = true
                };
            }

            return new InputReferenceResolutionResult
            {
                Exists = false,
                Message = "1Password reference '" + input.Key + "' is configured, but the host is missing an OP service-account, Connect, or CLI session credential."
            };
        }

        private static bool HasAnyEnvironmentValue(params string[] variableNames)
        {
            foreach (string variableName in variableNames)
            {
                if (!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variableName)))
                    return true;
            }

            return false;
        }

        private static VesselDeploymentMetadata BuildDeploymentMetadata(WorkflowProfile profile)
        {
            List<WorkflowEnvironmentProfile> environments = profile.Environments ?? new List<WorkflowEnvironmentProfile>();
            return new VesselDeploymentMetadata
            {
                EnvironmentCount = environments.Count(environment => !String.IsNullOrWhiteSpace(environment.EnvironmentName)),
                HasDeployCommand = environments.Any(environment => !String.IsNullOrWhiteSpace(environment.DeployCommand)),
                HasRollbackCommand = environments.Any(environment => !String.IsNullOrWhiteSpace(environment.RollbackCommand)),
                HasSmokeTestCommand = environments.Any(environment => !String.IsNullOrWhiteSpace(environment.SmokeTestCommand)),
                HasHealthCheckCommand = environments.Any(environment => !String.IsNullOrWhiteSpace(environment.HealthCheckCommand)),
                HasDeploymentVerificationCommand =
                    !String.IsNullOrWhiteSpace(profile.DeploymentVerificationCommand)
                    || environments.Any(environment => !String.IsNullOrWhiteSpace(environment.DeploymentVerificationCommand)),
                HasRollbackVerificationCommand =
                    !String.IsNullOrWhiteSpace(profile.RollbackVerificationCommand)
                    || environments.Any(environment => !String.IsNullOrWhiteSpace(environment.RollbackVerificationCommand))
            };
        }

        /// <summary>
        /// Compare the bare repository's landed default branch with the same branch on its push remote. Reviewers
        /// diff a branch against <c>origin/&lt;branch&gt;</c>, so a remote that lags the landed main shows landed work
        /// as foreign in every later diff. Tips that differ only by merge commits with the same tree are normal (a
        /// local landing and a merge-queue push each write their own merge) and are reported as Info. Tips whose
        /// content differs raise a Warning that names the vessel, both tips and the commit counts. The remote tip
        /// is fetched into the bare repository's object store only (no ref is written) when it is not already
        /// there. A probe that cannot reach the remote records why at debug level and adds no issue.
        /// </summary>
        private async Task ProbeBareRemoteDivergenceAsync(VesselReadinessResult result, Vessel vessel, string barePath, string defaultBranch)
        {
            string branch = defaultBranch.Trim();
            if (branch.Length == 0 || branch.StartsWith("-", StringComparison.Ordinal)) return;
            string branchRef = "refs/heads/" + branch;
            try
            {
                string bareTip = (await RunGitCommandAsync(barePath, "rev-parse", "--verify", "--quiet", branchRef + "^{commit}").ConfigureAwait(false)).Trim();
                string remoteListing = await RunGitCommandAsync(barePath, "ls-remote", "origin", branchRef).ConfigureAwait(false);
                string remoteTip = remoteListing
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Split('\t'))
                    .Where(parts => parts.Length == 2 && String.Equals(parts[1].Trim(), branchRef, StringComparison.Ordinal))
                    .Select(parts => parts[0].Trim())
                    .FirstOrDefault() ?? String.Empty;
                if (bareTip.Length == 0 || remoteTip.Length == 0 || String.Equals(bareTip, remoteTip, StringComparison.OrdinalIgnoreCase)) return;

                if (!await CommitExistsAsync(barePath, remoteTip).ConfigureAwait(false))
                {
                    // An empty refmap keeps the fetch from updating any ref, so the landed branch is never moved.
                    await RunGitCommandAsync(barePath, "fetch", "--quiet", "--no-tags", "--refmap=", "origin", branchRef).ConfigureAwait(false);
                }
                if (!await CommitExistsAsync(barePath, remoteTip).ConfigureAwait(false))
                {
                    AddIssue(result, BareRemoteContentDriftIssueCode, ReadinessSeverityEnum.Warning,
                        "Push remote differs from the landed branch",
                        "Vessel " + vessel.Name + ": origin/" + branch + " is at " + ShortSha(remoteTip) + " but the landed " + branch + " is at "
                        + ShortSha(bareTip) + ", and the remote commit could not be read to compare content. Reviewers who diff against origin/"
                        + branch + " may see landed work as foreign.",
                        vessel.Name);
                    return;
                }

                int bareOnly = ParseCount(await RunGitCommandAsync(barePath, "rev-list", "--count", remoteTip + ".." + bareTip).ConfigureAwait(false));
                int remoteOnly = ParseCount(await RunGitCommandAsync(barePath, "rev-list", "--count", bareTip + ".." + remoteTip).ConfigureAwait(false));
                string changed = await RunGitCommandAsync(barePath, "diff", "--name-only", remoteTip, bareTip, "--").ConfigureAwait(false);
                int changedFiles = changed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                string tips = "Vessel " + vessel.Name + ": the landed " + branch + " is at " + ShortSha(bareTip) + " and origin/" + branch + " is at "
                    + ShortSha(remoteTip) + "; the landed branch has " + bareOnly + " commit(s) the remote lacks and the remote has " + remoteOnly
                    + " commit(s) the landed branch lacks.";
                if (changedFiles == 0)
                {
                    AddIssue(result, BareRemoteSameContentIssueCode, ReadinessSeverityEnum.Info,
                        "Push remote holds the landed content under other commits",
                        tips + " Their content is identical, so this is normal and needs no action; do not reset either branch.",
                        vessel.Name);
                    return;
                }

                AddIssue(result, BareRemoteContentDriftIssueCode, ReadinessSeverityEnum.Warning,
                    "Push remote differs from the landed branch",
                    tips + " " + changedFiles + " file(s) differ. Reviewers who diff against origin/" + branch
                        + " see that drift as foreign work; push the landed " + branch + " to origin before trusting such a diff.",
                    vessel.Name);
            }
            catch (Exception ex)
            {
                _Logging.Debug("[VesselReadinessService] bare-versus-remote divergence probe skipped for vessel " + vessel.Id + ": " + ex.Message);
            }
        }

        private static async Task<bool> CommitExistsAsync(string repositoryPath, string sha)
        {
            try
            {
                await RunGitCommandAsync(repositoryPath, "cat-file", "-e", sha + "^{commit}").ConfigureAwait(false);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static int ParseCount(string output)
        {
            return Int32.TryParse(output.Trim(), out int count) ? count : 0;
        }

        private static string ShortSha(string sha)
        {
            return sha.Length > 12 ? sha.Substring(0, 12) : sha;
        }

        private static async Task<string> RunGitCommandAsync(string workingDirectory, params string[] args)
        {
            // Network git (fetch) shares the admiral's git timeout; no prompt can hold the probe open.
            TimeSpan timeout = GitProcessTimeouts.Resolve();
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(workingDirectory, args), timeout)
            {
                OutputLimitBytes = 1024 * 1024
            };
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request).ConfigureAwait(false);
            if (result.TimedOut)
                throw new TimeoutException("git " + args[0] + " timed out after " + timeout.TotalSeconds.ToString("F0") + " seconds.");
            if (result.ExitCode != 0)
                throw new InvalidOperationException(String.IsNullOrWhiteSpace(result.StandardError) ? "git failed." : result.StandardError.Trim());
            return result.StandardOutput;
        }

        private sealed class InputReferenceResolutionResult
        {
            public bool Exists { get; set; } = false;
            public string? Message { get; set; } = null;
        }
    }
}

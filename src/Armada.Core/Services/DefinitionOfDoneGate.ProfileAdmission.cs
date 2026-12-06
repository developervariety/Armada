namespace Armada.Core.Services
{
    using Armada.Core.Models;
    public partial class DefinitionOfDoneGate
    {
        /// <summary>Private shared durable native lock root. Required only for explicitly declared admission.</summary>
        public string? ProfileAdmissionDirectory { get; set; }

        private static bool ProfileResourceCleanupProven(BoundedProcessResult result) =>
            !result.StillRunningAfterKill && result.KillError == null && result.ContainmentSweepError == null
            && result.ContainmentUnreadableProcesses == 0 && !result.OutputDrainTimedOut;
        private DefinitionOfDoneResult AttachProfileAdmissionFailure(DefinitionOfDoneResult execution, BoundedProcessResult runner,
            string label, string? refusal)
        {
            if (refusal == null) return execution;
            string proof = "DoD profile admission cleanup: " + refusal
                + "; runner_timed_out=" + runner.TimedOut + "; runner_cancelled=" + runner.Cancelled
                + "; still_running_after_kill=" + runner.StillRunningAfterKill + "; kill_error_present=" + (runner.KillError != null)
                + "; containment_sweep_error_present=" + (runner.ContainmentSweepError != null)
                + "; containment_unreadable_processes=" + runner.ContainmentUnreadableProcesses
                + "; output_drain_timed_out=" + runner.OutputDrainTimedOut;
            // Cleanup uncertainty cannot turn a genuine test/nonzero/deadline failure into another primary outcome.
            // A command that otherwise passed is not a successful gate until this trusted cleanup proof succeeds.
            if (execution.Passed)
            {
                execution.Passed = false;
                execution.ExitCode = -1;
                execution.CommandLabel = label;
                execution.FailureClass = Armada.Core.Enums.DefinitionOfDoneFailureClassEnum.Infra;
            }
            execution.RunnerOutputIncomplete = true;
            if (execution.FailedTestNames?.Count > 0) execution.FailedTestNamesOverflow = true;
            execution.OutputTail = BuildDiagnosticText((execution.OutputTail ?? String.Empty) + Environment.NewLine + proof);
            execution.GateCommandOutput = (execution.GateCommandOutput ?? CombineOutput(runner.StandardOutput, runner.StandardError))
                + Environment.NewLine + proof;
            return execution;
        }

    }
}

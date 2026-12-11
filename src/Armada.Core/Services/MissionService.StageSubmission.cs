namespace Armada.Core.Services
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    public partial class MissionService
    {
        #region Private-Methods

        /// <summary>
        /// Read the typed submission completion should prefer for this attempt. A read failure is logged with its
        /// reason and completion falls back to the captain's marker text.
        /// </summary>
        private async Task<StageSubmission?> ReadPreferredSubmissionAsync(Mission mission, CancellationToken token)
        {
            if (_Database.StageSubmissions == null) return null;
            try
            {
                StageSubmission? preferred = await StageSubmissionService.ReadPreferredAsync(_Database, mission, token).ConfigureAwait(false);
                if (preferred != null)
                    _Logging.Info(_Header + "mission " + mission.Id + " completes from typed " + preferred.Kind
                        + " submission " + preferred.Id + "; marker text stays as the fallback");
                return preferred;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging.Warn(_Header + "could not read typed submissions of mission " + mission.Id
                    + "; completion uses the marker text: " + ex.Message);
                return null;
            }
        }

        #endregion
    }
}

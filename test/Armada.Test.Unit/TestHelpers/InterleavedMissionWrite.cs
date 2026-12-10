namespace Armada.Test.Unit.TestHelpers
{
    using System;
    using System.Reflection;
    using System.Runtime.ExceptionServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Saves a competing change to one mission just before each checked save of it, so the checked save
    /// sees the row changed since its read. Every other database operation is forwarded unchanged.
    /// </summary>
    public class InterleavedMissionWrite : DispatchProxy
    {
        #region Private-Members

        private IMissionMethods _Inner = null!;
        private string _MissionId = String.Empty;
        private int _Remaining;
        private int _CheckedSaves;
        private Action<Mission> _Change = mission => { };

        #endregion

        #region Public-Members

        /// <summary>Number of checked saves of the mission seen so far.</summary>
        public int CheckedSaves => _CheckedSaves;

        #endregion

        #region Public-Methods

        /// <summary>Install the competing writer.</summary>
        /// <param name="database">Real test provider.</param>
        /// <param name="missionId">Mission whose checked saves meet a competing write.</param>
        /// <param name="competingWrites">Number of checked saves that meet a competing write.</param>
        /// <param name="change">Change the competing writer saves.</param>
        /// <returns>The installed control.</returns>
        public static InterleavedMissionWrite Install(DatabaseDriver database, string missionId, int competingWrites, Action<Mission> change)
        {
            IMissionMethods methods = Create<IMissionMethods, InterleavedMissionWrite>();
            InterleavedMissionWrite control = (InterleavedMissionWrite)(object)methods;
            control._Inner = database.Missions;
            control._MissionId = missionId;
            control._Remaining = competingWrites;
            control._Change = change ?? throw new ArgumentNullException(nameof(change));
            typeof(DatabaseDriver).GetProperty(nameof(DatabaseDriver.Missions))!.SetValue(database, methods);
            return control;
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) throw new ArgumentNullException(nameof(targetMethod));
            if (targetMethod.Name == nameof(IMissionMethods.TryUpdateIfUnchangedAsync)
                && args?.Length > 0 && args[0] is Mission mission && mission.Id == _MissionId)
                return SaveAfterCompetingWriteAsync(targetMethod, args);
            return Forward(targetMethod, args);
        }

        #endregion

        #region Private-Methods

        private async Task<MissionWriteOutcomeEnum> SaveAfterCompetingWriteAsync(MethodInfo method, object?[] args)
        {
            Interlocked.Increment(ref _CheckedSaves);
            if (Interlocked.Decrement(ref _Remaining) >= 0)
            {
                Mission competing = (await _Inner.ReadAsync(_MissionId).ConfigureAwait(false))!;
                _Change(competing);
                await Task.Delay(2).ConfigureAwait(false);
                await _Inner.UpdateAsync(competing).ConfigureAwait(false);
            }

            return await ((Task<MissionWriteOutcomeEnum>)Forward(method, args)!).ConfigureAwait(false);
        }

        private object? Forward(MethodInfo method, object?[]? args)
        {
            try { return method.Invoke(_Inner, args); }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        #endregion
    }
}

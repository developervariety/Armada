namespace Armada.Core.Database
{
    using System.Collections.Generic;
    using System.Data;
    using System.Text.Json;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// The stage_submissions row-to-model contract, shared by every provider. An errors document that is null or
    /// blank reads as no errors.
    /// </summary>
    internal static class StageSubmissionColumns
    {
        private static readonly JsonSerializerOptions _Json = new JsonSerializerOptions();

        /// <summary>
        /// Read a stage_submissions row.
        /// </summary>
        /// <param name="record">Reader positioned on a stage_submissions row.</param>
        /// <param name="values">Provider value converter.</param>
        /// <returns>The submission.</returns>
        internal static StageSubmission Read(IDataRecord record, StoredValueConverter values)
        {
            StoredRow row = new StoredRow(record, values, "StageSubmission");
            StageSubmission submission = new StageSubmission();
            submission.Id = row.Text("id");
            submission.TenantId = row.NullableText("tenant_id");
            submission.UserId = row.NullableText("user_id");
            submission.MissionId = row.Text("mission_id");
            submission.AttemptId = row.NullableText("attempt_id");
            submission.CaptainId = row.NullableText("captain_id");
            submission.Persona = row.NullableText("persona");
            submission.Kind = row.Enum<StageSubmissionKindEnum>("kind", ignoreCase: true);
            submission.PayloadJson = row.Text("payload_json");
            submission.Valid = row.Bool("valid");
            submission.Errors = row.Json<List<string>>("errors_json", _Json) ?? new List<string>();
            submission.CreatedUtc = row.Utc("created_utc");
            return submission;
        }

        /// <summary>
        /// Bind every stored stage_submissions column, each in the form its provider stores it.
        /// </summary>
        /// <param name="parameters">Parameters of a command addressing the stage_submissions table.</param>
        /// <param name="submission">Row to bind.</param>
        internal static void Write(StoredParameters parameters, StageSubmission submission)
        {
            parameters
                .Text("id", submission.Id)
                .Text("tenant_id", submission.TenantId)
                .Text("user_id", submission.UserId)
                .Text("mission_id", submission.MissionId)
                .Text("attempt_id", submission.AttemptId)
                .Text("captain_id", submission.CaptainId)
                .Text("persona", submission.Persona)
                .Text("kind", submission.Kind.ToString())
                .Text("payload_json", submission.PayloadJson ?? "{}")
                .Bool("valid", submission.Valid)
                .Text("errors_json", submission.Errors == null || submission.Errors.Count == 0 ? null : JsonSerializer.Serialize(submission.Errors, _Json))
                .Utc("created_utc", submission.CreatedUtc);
        }
    }
}

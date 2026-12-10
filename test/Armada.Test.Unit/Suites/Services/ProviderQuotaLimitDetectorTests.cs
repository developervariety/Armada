namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Common;

    /// <summary>Tests for provider quota limit detection and retry parsing.</summary>
    public sealed class ProviderQuotaLimitDetectorTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "Provider Quota Limit Detector";

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("IsQuotaLimitSignal_UsageLimitPhrase_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("You've hit your usage limit for Codex"),
                    "usage limit phrase should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_ClaudeSessionLimitPhrase_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("You've hit your session limit · resets 5:40am (UTC)"),
                    "Claude session-limit phrase should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsProviderAccountSpendLimitSignal_DailySpendCap_ReturnsTrue", () =>
            {
                // The exact account-wide daily cap message that previously went undetected and
                // cascade-cancelled voyages instead of benching the provider group.
                string msg = "Daily spend limit of $2000.00 reached for this user. Contact an admin to increase or remove the limit.";
                AssertTrue(ProviderQuotaLimitDetector.IsProviderAccountSpendLimitSignal(msg),
                    "Daily spend cap must be recognised as an account-wide spend limit");
                // It must ALSO count as a quota signal so the recoverable re-route path fires.
                AssertTrue(ProviderQuotaLimitDetector.IsQuotaLimitSignal(msg),
                    "Daily spend cap must also register as a quota signal so the mission re-routes");
                return Task.CompletedTask;
            });

            await RunTest("IsProviderAccountSpendLimitSignal_OrdinaryFailures_ReturnFalse", () =>
            {
                AssertFalse(ProviderQuotaLimitDetector.IsProviderAccountSpendLimitSignal("Assert.Equal() Failure"),
                    "A plain test failure is not an account spend cap");
                AssertFalse(ProviderQuotaLimitDetector.IsProviderAccountSpendLimitSignal("insufficient_quota"),
                    "A per-key quota error is not the account-wide spend cap");
                AssertFalse(ProviderQuotaLimitDetector.IsProviderAccountSpendLimitSignal(null),
                    "Null is not an account spend cap");
                return Task.CompletedTask;
            });

            await RunTest("IsProviderSafeguardBlockSignal_ProviderContentGates_ReturnTrue_ModelNeutral", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(
                        "API Error: claude-opus-5 has safety measures that flagged this message for a cybersecurity topic"),
                    "the Claude cyber-safeguard block must be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(
                        "Error code: 400 - {'error': {'code': 'content_policy_violation'}}"),
                    "a generic provider content-policy block must be detected (provider-neutral)");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(
                        "The request was refused: the safety system blocked this response"),
                    "a generic safety-system block must be detected");
                // Newer Claude / Claude Code safeguard phrasing. The ClaudeCode CLI reuses a
                // "rate_limit_event" stream event for several distinct failure modes; the API
                // error text below is what distinguishes a safeguard refusal from a quota
                // exhaustion and must be recognised by the provider-neutral classifier.
                AssertTrue(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(
                        "API Error: Opus 5's safeguards flagged this message (https://www.anthropic.com/legal/aup). "
                        + "Our intentionally broad safeguards allow us to deliver more capabilities faster, "
                        + "but can sometimes flag legitimate coding, cybersecurity, and biology tasks. "
                        + "Claude Code can't respond to this message with Opus 5."),
                    "the new Opus 5 safeguards refusal must be detected (provider-neutral)");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(
                        "Request denied: safeguards flagged this message for review"),
                    "the standalone 'safeguards flagged this message' phrase must be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(
                        "Claude Code can't respond to this message with the requested model."),
                    "the standalone 'Claude Code can't respond to this message' phrase must be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsProviderSafeguardBlockSignal_OrdinaryAndQuotaFailures_ReturnFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal("Build failed: CS0103 the name 'foo' does not exist"),
                    "an ordinary build failure must NOT be treated as a safeguard block");
                AssertFalse(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal("You've hit your usage limit; rate limit exceeded"),
                    "a quota/rate-limit failure must NOT be treated as a safeguard block");
                AssertFalse(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(null),
                    "null text must not be a safeguard block");
                // Locks the safeguard-vs-quota split: a rate-limit message that does NOT contain
                // any safeguard phrase must still match IsQuotaLimitSignal but NOT the safeguard
                // classifier. This is the contract the failure-reason builder relies on.
                string rateLimitOnly = "You've hit your session limit · resets 5:40am (UTC)";
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal(rateLimitOnly),
                    "a session-limit message must still register as a quota signal");
                AssertFalse(
                    ProviderQuotaLimitDetector.IsProviderSafeguardBlockSignal(rateLimitOnly),
                    "a session-limit message must NOT register as a safeguard block");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_FullDate_ReturnsThatDate", () =>
            {
                DateTime referenceUtc = new DateTime(2030, 7, 20, 0, 14, 0, DateTimeKind.Utc);
                string text = "ERROR: Please try again at Jul 25th, 2030 7:22 AM.";

                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);

                AssertNotNull(retryAfterUtc, "dated retry hint should parse");
                AssertEqual(2030, retryAfterUtc!.Value.Year, "year should come from the message");
                AssertEqual(7, retryAfterUtc.Value.Month, "month should come from the message");
                AssertEqual(25, retryAfterUtc.Value.Day, "day must be the 25th, not the reference day");
                AssertTrue(
                    retryAfterUtc.Value - referenceUtc > TimeSpan.FromDays(4),
                    "quarantine must span the real limit window, not minutes");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_ClaudeEpochSuffix_ParsesAbsoluteInstant", () =>
            {
                // Claude Code publishes the reset instant as a unix epoch appended to the message
                // rather than as prose, so no text pattern would ever match it.
                DateTime referenceUtc = new DateTime(2026, 7, 20, 1, 0, 0, DateTimeKind.Utc);
                DateTime expectedUtc = new DateTime(2026, 7, 20, 6, 0, 0, DateTimeKind.Utc);
                long epochSeconds = new DateTimeOffset(expectedUtc).ToUnixTimeSeconds();
                string text = "Claude AI usage limit reached|" + epochSeconds;

                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);

                AssertNotNull(retryAfterUtc, "epoch reset hint should parse");
                AssertEqual(expectedUtc, retryAfterUtc!.Value, "epoch should decode to the exact reset instant");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_ClaudeEpochMilliseconds_ParsesAbsoluteInstant", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 7, 20, 1, 0, 0, DateTimeKind.Utc);
                DateTime expectedUtc = new DateTime(2026, 7, 20, 6, 0, 0, DateTimeKind.Utc);
                long epochMs = new DateTimeOffset(expectedUtc).ToUnixTimeMilliseconds();
                string text = "Claude AI usage limit reached|" + epochMs;

                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);

                AssertNotNull(retryAfterUtc, "millisecond epoch should parse");
                AssertEqual(expectedUtc, retryAfterUtc!.Value, "13-digit epoch should be treated as milliseconds");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_ClaudeResetAtPhrase_Parses", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 7, 20, 6, 0, 0, DateTimeKind.Utc);
                string text = "Claude usage limit reached. Your limit will reset at 9:30 PM";

                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);

                AssertNotNull(retryAfterUtc, "'will reset at' phrasing should parse");
                AssertEqual(21, retryAfterUtc!.Value.Hour, "hour should come from the message");
                return Task.CompletedTask;
            });

            await RunTest("GetQuotaFallbackWindow_OpenCode_IsThreeDays", () =>
            {
                // OpenCode reports the limit but never publishes a reset time, so nothing is
                // parseable and the fallback is the ONLY thing preventing an immediate re-release
                // into an exhausted account.
                TimeSpan? window = ProviderQuotaLimitDetector.GetQuotaFallbackWindow(AgentRuntimeEnum.OpenCode);

                AssertNotNull(window, "OpenCode must have an explicit fallback window");
                AssertEqual(TimeSpan.FromDays(3), window!.Value, "OpenCode fallback should be 3 days");
                return Task.CompletedTask;
            });

            await RunTest("GetQuotaFallbackWindow_ClaudeCode_IsFiveHourRollingWindow", () =>
            {
                TimeSpan? window = ProviderQuotaLimitDetector.GetQuotaFallbackWindow(AgentRuntimeEnum.ClaudeCode);

                AssertNotNull(window, "ClaudeCode should have a fallback window");
                AssertEqual(TimeSpan.FromHours(5), window!.Value, "ClaudeCode fallback should track its 5-hour window");
                return Task.CompletedTask;
            });

            await RunTest("ResolveQuotaRetryAfterUtc_OpenCodeWithNoPublishedTime_UsesThreeDayFallback", () =>
            {
                // OpenCode reports the limit with no reset time at all. Before the fallback the
                // caller got null and applied the short default backoff, releasing the captain
                // straight back into an exhausted account.
                DateTime referenceUtc = new DateTime(2026, 7, 20, 1, 0, 0, DateTimeKind.Utc);
                string text = "opencode: request failed - usage limit exceeded for this account";

                DateTime? deadline = ProviderQuotaLimitDetector.ResolveQuotaRetryAfterUtc(
                    text, AgentRuntimeEnum.OpenCode, referenceUtc);

                AssertNotNull(deadline, "OpenCode quota failure must still yield a deadline");
                AssertEqual(referenceUtc.AddDays(3), deadline!.Value, "should bench OpenCode for 3 days");
                return Task.CompletedTask;
            });

            await RunTest("ResolveQuotaRetryAfterUtc_PublishedTimeBeatsRuntimeFallback", () =>
            {
                // A provider-published reset time is always more accurate than our per-runtime
                // guess, so it must win even for a runtime that has a fallback window.
                DateTime referenceUtc = new DateTime(2026, 7, 20, 1, 0, 0, DateTimeKind.Utc);
                DateTime expectedUtc = new DateTime(2026, 7, 20, 4, 0, 0, DateTimeKind.Utc);
                long epochSeconds = new DateTimeOffset(expectedUtc).ToUnixTimeSeconds();
                string text = "Claude AI usage limit reached|" + epochSeconds;

                DateTime? deadline = ProviderQuotaLimitDetector.ResolveQuotaRetryAfterUtc(
                    text, AgentRuntimeEnum.ClaudeCode, referenceUtc);

                AssertEqual(expectedUtc, deadline!.Value, "published epoch should win over the 5-hour fallback");
                return Task.CompletedTask;
            });

            await RunTest("ResolveQuotaRetryAfterUtc_UnknownRuntimeNoPublishedTime_ReturnsNullForConfiguredDefault", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 7, 20, 1, 0, 0, DateTimeKind.Utc);

                AssertNull(
                    ProviderQuotaLimitDetector.ResolveQuotaRetryAfterUtc("quota exceeded", AgentRuntimeEnum.Cursor, referenceUtc),
                    "runtime without a fallback window should defer to the configured default backoff");
                return Task.CompletedTask;
            });

            await RunTest("GetQuotaFallbackWindow_UnknownRuntime_UsesConfiguredDefault", () =>
            {
                // Null means "fall through to CaptainQuarantineSettings.DefaultBackoffSeconds";
                // runtimes that publish a usable reset time must not be force-benched for days.
                AssertNull(
                    ProviderQuotaLimitDetector.GetQuotaFallbackWindow(AgentRuntimeEnum.Codex),
                    "Codex publishes a dated reset time, so it should use the configured default");
                AssertNull(
                    ProviderQuotaLimitDetector.GetQuotaFallbackWindow(null),
                    "unknown runtime should use the configured default");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_DatedHintWithoutOrdinalSuffix_Parses", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 7, 20, 0, 14, 0, DateTimeKind.Utc);
                string text = "usage limit reached, try again at 2026-08-01 09:30.";

                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);

                AssertNotNull(retryAfterUtc, "ISO-style dated hint should parse");
                AssertEqual(2026, retryAfterUtc!.Value.Year, "year should come from the message");
                AssertEqual(8, retryAfterUtc.Value.Month, "month should come from the message");
                AssertEqual(1, retryAfterUtc.Value.Day, "day should come from the message");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_ClockOnlyHint_StillAnchorsToReferenceDay", () =>
            {
                // The dated path must not swallow bare clock times: "7:22 AM" has no date component,
                // so it should keep anchoring to the reference day rather than being treated as absolute.
                DateTime referenceUtc = new DateTime(2026, 7, 20, 6, 0, 0, DateTimeKind.Utc);
                string text = "You've hit your limit. try again at 7:22 AM";

                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);

                AssertNotNull(retryAfterUtc, "clock-only hint should still parse");
                AssertEqual(20, retryAfterUtc!.Value.Day, "clock-only hint should stay on the reference day");
                AssertEqual(7, retryAfterUtc.Value.Hour, "hour should come from the message");
                AssertTrue(retryAfterUtc.Value > referenceUtc, "retry time should be in the future");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_TryAgainAtPhrase_ReturnsFutureUtc", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 22, 0, 0, DateTimeKind.Utc);
                string text = "You've hit your limit. try again at 11:57 PM";
                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);
                AssertNotNull(retryAfterUtc, "retry time should parse");
                AssertTrue(retryAfterUtc!.Value > referenceUtc, "retry time should be in the future");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_ChatGptUsageLimitStderr_ReturnsTrue", () =>
            {
                // Real-world signature: codex gpt-5.5 captains hitting the ChatGPT usage cap,
                // exiting code 1 within seconds with this exact stderr.
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal(
                        "[stderr] You've hit your usage limit. Upgrade to Pro (https://openai.com/chatgpt/pricing) or try again at 11:12 AM."),
                    "ChatGPT usage-limit stderr should be detected");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_ChatGptUsageLimitStderr_ParsesResetTime", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 14, 0, 0, DateTimeKind.Utc);
                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(
                    "[stderr] You've hit your usage limit. Upgrade to Pro or try again at 11:12 AM.",
                    referenceUtc);
                AssertNotNull(retryAfterUtc, "published reset time should parse from the ChatGPT stderr");
                AssertEqual(11, retryAfterUtc!.Value.Hour, "retry hour should be preserved");
                AssertEqual(12, retryAfterUtc.Value.Minute, "retry minute should be preserved");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_CodexStreamErrorUsageLimit_ReturnsTrue", () =>
            {
                // Codex CLI surfaces the cap as a raw stream-error line (no [stderr] prefix) when the
                // process exits code 1 within seconds; the "usage limit" substring must still trip the detector.
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal(
                        "stream error: stream disconnected before completion: You've reached your usage limit."),
                    "codex stream-error usage-limit line should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_ThrottleAndOverloadStatusForms_ReturnTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("stream error: exceeded retry limit, last status: 429 Too Many Requests"),
                    "a 429 throttle at exit must bench the captain, not fail the mission");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("API Error: 529 {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}"),
                    "a provider overload at exit must bench the captain, not fail the mission");
                AssertFalse(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("at Parser.Read() in Parser.cs:line 429"),
                    "a bare number is not a status form");
                AssertFalse(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("Pool capacity exceeded"),
                    "a crash naming a capacity is not a provider overload");
                return Task.CompletedTask;
            });

            await RunTest("ResolveQuotaRetryAfterUtc_ThrottleWithoutResetTime_UsesDefaultBackoff", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 22, 0, 0, DateTimeKind.Utc);
                AssertNull(
                    ProviderQuotaLimitDetector.ResolveQuotaRetryAfterUtc("last status: 429 Too Many Requests", AgentRuntimeEnum.ClaudeCode, referenceUtc),
                    "a throttle clears quickly and must take the configured default backoff, not the usage-cap window");
                AssertEqual(
                    referenceUtc.AddHours(5),
                    ProviderQuotaLimitDetector.ResolveQuotaRetryAfterUtc("You've hit your usage limit", AgentRuntimeEnum.ClaudeCode, referenceUtc),
                    "an exhausted allowance keeps the usage-cap window");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_UnrelatedError_ReturnsFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("Agent process exited with code 1"),
                    "generic exit should not be treated as quota");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_QuotaKeyword_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("Error: monthly quota exceeded for this org"),
                    "quota keyword should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_RateLimitKeyword_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("HTTP 429: rate limit reached, slow down"),
                    "rate limit keyword should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_InsufficientQuotaToken_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("{\"error\":{\"code\":\"insufficient_quota\"}}"),
                    "insufficient_quota token should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_StderrPrefixStripped_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsQuotaLimitSignal("[stderr] You've hit your limit. try again later."),
                    "stderr-prefixed quota signal should be detected after normalization");
                return Task.CompletedTask;
            });

            await RunTest("IsQuotaLimitSignal_NullOrWhitespace_ReturnsFalse", () =>
            {
                AssertFalse(ProviderQuotaLimitDetector.IsQuotaLimitSignal(null), "null should not be a quota signal");
                AssertFalse(ProviderQuotaLimitDetector.IsQuotaLimitSignal(""), "empty should not be a quota signal");
                AssertFalse(ProviderQuotaLimitDetector.IsQuotaLimitSignal("   \t  "), "whitespace should not be a quota signal");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_InsufficientCredits_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("insufficient credits for this account"),
                    "credit phrase should be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("{\"error\":{\"code\":\"insufficient_credits\"}}"),
                    "insufficient_credits token should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_AuthKeywords_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("HTTP 401: unauthorized"),
                    "unauthorized should be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("invalid_api_key supplied"),
                    "invalid_api_key should be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("authentication failed for provider"),
                    "authentication should be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("Failed to authenticate. API Error: 403"),
                    "the canonical CLI auth-failure phrasing must be detected (verb form)");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("Failed to authenticate. API Error: 403 \u9884\u6263\u8D39\u989D\u5EA6\u5931\u8D25"),
                    "an auth failure whose balance detail is non-English must still be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("permission_denied for resource"),
                    "permission_denied should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_BillingPayment_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("billing account suspended"),
                    "billing keyword should be detected");
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("payment required to continue"),
                    "payment keyword should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_StderrPrefixStripped_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("[stderr] invalid_api_key for this org"),
                    "stderr-prefixed auth signal should be detected after normalization");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_UnrelatedError_ReturnsFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("unknown model 'gpt-99'"),
                    "genuine model errors should not be treated as credit/auth bench signals");
                AssertFalse(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("You've hit your usage limit for Codex"),
                    "quota-only text should not match the credit/auth classifier");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_NullOrWhitespace_ReturnsFalse", () =>
            {
                AssertFalse(ProviderQuotaLimitDetector.IsCreditAuthBenchSignal(null), "null should not be a credit/auth signal");
                AssertFalse(ProviderQuotaLimitDetector.IsCreditAuthBenchSignal(""), "empty should not be a credit/auth signal");
                AssertFalse(ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("   \t  "), "whitespace should not be a credit/auth signal");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_RetryEarlierThanReference_RollsToNextDay", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 23, 0, 0, DateTimeKind.Utc);
                string text = "You've hit your limit. try again at 10:00 AM";
                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(text, referenceUtc);
                AssertNotNull(retryAfterUtc, "retry time should parse");
                AssertTrue(retryAfterUtc!.Value > referenceUtc, "earlier clock time must roll forward past reference");
                AssertEqual(19, retryAfterUtc.Value.Day, "retry should land on the next calendar day");
                AssertEqual(10, retryAfterUtc.Value.Hour, "retry hour should be preserved");
                AssertEqual(DateTimeKind.Utc, retryAfterUtc.Value.Kind, "parsed retry time should be UTC");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_NoRetryPhrase_ReturnsNull", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 22, 0, 0, DateTimeKind.Utc);
                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(
                    "You've hit your usage limit for Codex", referenceUtc);
                AssertNull(retryAfterUtc, "no try-again phrase should yield null");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_NullText_ReturnsNull", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 22, 0, 0, DateTimeKind.Utc);
                AssertNull(ProviderQuotaLimitDetector.TryParseRetryAfterUtc(null, referenceUtc), "null text should yield null");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_MalformedTimeToken_ReturnsNull", () =>
            {
                DateTime referenceUtc = new DateTime(2026, 6, 18, 22, 0, 0, DateTimeKind.Utc);
                DateTime? retryAfterUtc = ProviderQuotaLimitDetector.TryParseRetryAfterUtc(
                    "try again at 99:99 PM", referenceUtc);
                AssertNull(retryAfterUtc, "unparseable clock token should yield null");
                return Task.CompletedTask;
            });

            await RunTest("IsCodexUsageLimitCrash_CodexSignature_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCodexUsageLimitCrash(
                        1,
                        TimeSpan.FromSeconds(3),
                        "You've hit your usage limit. Upgrade to Pro or try again at 11:12 AM."),
                    "codex exit-1 usage-limit crash should be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsCodexUsageLimitCrash_TryAgainAtOnly_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCodexUsageLimitCrash(
                        1,
                        TimeSpan.FromSeconds(2),
                        "try again at 11:12 AM"),
                    "codex crash with only try-again-at text should still be detected");
                return Task.CompletedTask;
            });

            await RunTest("IsCodexUsageLimitCrash_OrdinaryExitOne_ReturnsFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsCodexUsageLimitCrash(
                        1,
                        TimeSpan.FromSeconds(3),
                        "Agent process exited with code 1"),
                    "ordinary exit-1 failure without usage-limit text must not be treated as codex quota crash");
                return Task.CompletedTask;
            });

            await RunTest("IsCodexUsageLimitCrash_LongRuntime_ReturnsFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsCodexUsageLimitCrash(
                        1,
                        TimeSpan.FromMinutes(5),
                        "You've hit your usage limit. try again at 11:12 AM."),
                    "long-running exit-1 with usage-limit text should not match the codex crash signature");
                return Task.CompletedTask;
            });

            await RunTest("IsCodexUsageLimitCrash_NonOneExitCode_ReturnsFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsCodexUsageLimitCrash(
                        2,
                        TimeSpan.FromSeconds(3),
                        "You've hit your usage limit. try again at 11:12 AM."),
                    "non-1 exit code should not match the codex crash signature");
                return Task.CompletedTask;
            });

            await RunTest("IsCodexUsageLimitCrash_NullOutput_ReturnsFalse", () =>
            {
                AssertFalse(
                    ProviderQuotaLimitDetector.IsCodexUsageLimitCrash(1, TimeSpan.FromSeconds(3), null),
                    "null output should not match the codex crash signature");
                return Task.CompletedTask;
            });

            await RunTest("IsCreditAuthBenchSignal_InsufficientBalance_ReturnsTrue", () =>
            {
                AssertTrue(
                    ProviderQuotaLimitDetector.IsCreditAuthBenchSignal("API Error: 402 Insufficient balance. Please top up your account."),
                    "an insufficient-balance failure must bench the captain like a credit failure");
                return Task.CompletedTask;
            });

            DateTime reference = new DateTime(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc);

            await RunTest("TryParseRetryAfterUtc_NumericRetryAfterSeconds_ReturnsOffset", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("HTTP 429 Too Many Requests. Retry-After: 120", reference);
                AssertEqual(reference.AddSeconds(120), parsed, "Retry-After seconds must resolve relative to the reference instant");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_RelativeSeconds_ReturnsOffset", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("Rate limit reached. Please try again in 30 seconds.", reference);
                AssertEqual(reference.AddSeconds(30), parsed, "relative seconds must resolve");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_RelativeMinutes_ReturnsOffset", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("Usage limit reached, try again in 15 min", reference);
                AssertEqual(reference.AddMinutes(15), parsed, "relative minutes must resolve");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_RelativeHours_ReturnsOffset", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("Quota exhausted; resets in 3 hours", reference);
                AssertEqual(reference.AddHours(3), parsed, "relative hours must resolve");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_RelativeBeyondOneDay_IsNotCapped", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("Weekly limit reached. Try again in 72 hours.", reference);
                AssertEqual(reference.AddHours(72), parsed, "a multi-day provider reset must not be discarded by a 24h cap");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_IsoTimestamp_ReturnsInstant", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("rate_limit_error: retry after 2026-09-15T18:30:00Z", reference);
                AssertEqual(new DateTime(2026, 9, 15, 18, 30, 0, DateTimeKind.Utc), parsed, "an ISO reset timestamp must resolve to that instant");
                AssertEqual(DateTimeKind.Utc, parsed!.Value.Kind, "the ISO instant must be UTC");
                return Task.CompletedTask;
            });

            await RunTest("TryParseRetryAfterUtc_RetryAfterZero_ReturnsNull", () =>
            {
                DateTime? parsed = ProviderQuotaLimitDetector.TryParseRetryAfterUtc("Retry-After: 0", reference);
                AssertNull(parsed, "a reset that is not in the future is not a usable deadline");
                return Task.CompletedTask;
            });

            await RunTest("IsResetTimeLine_EveryParsedForm_IsPreservedByStderrGate", () =>
            {
                AssertTrue(ProviderQuotaLimitDetector.IsResetTimeLine("try again at 7:22 AM"), "clock form");
                AssertTrue(ProviderQuotaLimitDetector.IsResetTimeLine("Please try again in 30 seconds"), "relative form");
                AssertTrue(ProviderQuotaLimitDetector.IsResetTimeLine("retry-after: 120"), "retry-after form");
                AssertTrue(ProviderQuotaLimitDetector.IsResetTimeLine("limit resets in 3 hours"), "resets-in form");
                AssertFalse(ProviderQuotaLimitDetector.IsResetTimeLine("compiling project"), "ordinary output");
                return Task.CompletedTask;
            });

            await RunTest("OpenModelErrors_ServerSignaturesWithoutAStatus_AreTyped", () =>
            {
                AssertEqual(RuntimeProviderErrorParser.OpenModelRunnerTerminated,
                    RuntimeProviderErrorParser.ParseStatusCue("Error: llama runner process has terminated: exit status 2")?.ErrorType,
                    "an Ollama runner crash is a terminated runner");
                AssertEqual(RuntimeProviderErrorParser.OpenModelRunnerTerminated,
                    RuntimeProviderErrorParser.ParseStatusCue("vllm.engine.async_llm_engine.AsyncEngineDeadError: Background loop has errored")?.ErrorType,
                    "a vLLM dead engine is a terminated runner");
                AssertEqual(RuntimeProviderErrorParser.OpenModelToolCallingUnsupported,
                    RuntimeProviderErrorParser.ParseStatusCue("registry.ollama.ai/library/gemma:2b does not support tools")?.ErrorType,
                    "a model without tool support is named");
                AssertEqual(RuntimeProviderErrorParser.OpenModelToolCallParseError,
                    RuntimeProviderErrorParser.ParseStatusCue("error parsing tool call: raw='{\"name\": ' err=unexpected end of JSON input")?.ErrorType,
                    "a malformed tool call is named");
                AssertEqual("llm_connection_error",
                    RuntimeProviderErrorParser.ParseStatusCue("litellm.APIConnectionError: OllamaException - connection refused")?.ErrorType,
                    "a LiteLLM connection failure is named");
                AssertEqual("authentication_error",
                    RuntimeProviderErrorParser.ParseStatusCue("litellm.AuthenticationError: Invalid proxy key")?.ErrorType,
                    "a LiteLLM authentication failure uses the shared authentication type");
                return Task.CompletedTask;
            });

            await RunTest("OpenModelErrors_OrdinaryToolOutputWithoutAStatus_IsNotAProviderError", () =>
            {
                AssertNull(RuntimeProviderErrorParser.ParseStatusCue("FATAL ERROR: Reached heap limit Allocation failed - JavaScript heap out of memory"),
                    "a build tool out-of-memory line is not a model server error");
                AssertNull(RuntimeProviderErrorParser.ParseStatusCue("error: file not found: model.cs"),
                    "a missing source file is not a missing model");
                AssertNull(RuntimeProviderErrorParser.ParseStatusCue("time=2026-01-01 level=INFO msg=\"loading model\""),
                    "an Ollama loading log line is not an error");
                return Task.CompletedTask;
            });

            await RunTest("OpenModelErrors_StatusCueCarriesTheServerErrorType", () =>
            {
                RuntimeProviderError? oom = RuntimeProviderErrorParser.ParseStatusCue("HTTP 500: model requires more system memory (12.0 GiB) than is available (4.1 GiB)");
                AssertEqual(500, oom?.HttpStatusCode, "the status is kept");
                AssertEqual(RuntimeProviderErrorParser.OpenModelOutOfMemory, oom?.ErrorType, "the memory failure is typed");

                RuntimeProviderError? context = RuntimeProviderErrorParser.ParseStatusCue("status code 400: This model's maximum context length is 8192 tokens");
                AssertEqual("context_limit_exceeded", context?.ErrorType, "a context overflow is typed");

                RuntimeProviderError? missing = RuntimeProviderErrorParser.ParseStatusCue("HTTP 404 model \"qwen3:32b\" not found, try pulling it first");
                AssertEqual("model_not_found", missing?.ErrorType, "a missing model is typed");

                RuntimeProviderError? schema = RuntimeProviderErrorParser.ParseStatusCue("HTTP 400 invalid tool schema for function read_file");
                AssertEqual("schema_validation_failed", schema?.ErrorType, "a 400 that names a tool schema is a schema failure");

                RuntimeProviderError? plain = RuntimeProviderErrorParser.ParseStatusCue("HTTP 503 Service Unavailable");
                AssertEqual(503, plain?.HttpStatusCode, "a plain status is kept");
                AssertNull(plain?.ErrorType, "a plain status names no error type");
                return Task.CompletedTask;
            });

            await RunTest("OpenModelErrors_ApiErrorFallsBackToTheMessageWhenTheBodyHasNoType", () =>
            {
                RuntimeProviderError? typed = RuntimeProviderErrorParser.ParseApiError("API Error: 400 {\"error\":{\"type\":\"invalid_request_error\",\"message\":\"context length exceeded\"}}");
                AssertEqual("invalid_request_error", typed?.ErrorType, "a machine type in the body wins");

                RuntimeProviderError? untyped = RuntimeProviderErrorParser.ParseApiError("API Error: 500 {\"error\":\"llama runner process has terminated: signal: killed\"}");
                AssertEqual(500, untyped?.HttpStatusCode, "the status is kept");
                AssertEqual(RuntimeProviderErrorParser.OpenModelRunnerTerminated, untyped?.ErrorType, "the message gives the type when the body has none");
                return Task.CompletedTask;
            });

            await RunTest("OpenModelErrors_NewTypesAreNotQuotaOrAuthEvidence", () =>
            {
                string[] types = new string[]
                {
                    RuntimeProviderErrorParser.OpenModelRunnerTerminated,
                    RuntimeProviderErrorParser.OpenModelOutOfMemory,
                    RuntimeProviderErrorParser.OpenModelToolCallingUnsupported,
                    RuntimeProviderErrorParser.OpenModelLoading,
                    RuntimeProviderErrorParser.OpenModelToolCallParseError
                };
                foreach (string type in types)
                {
                    RuntimeProviderError evidence = new RuntimeProviderError { ErrorType = type };
                    AssertFalse(ProviderQuotaLimitDetector.IsProviderQuotaError(evidence), type + " must not bench a captain as a quota failure");
                    AssertFalse(ProviderQuotaLimitDetector.IsProviderAuthError(evidence), type + " must not bench a captain as an auth failure");
                }
                return Task.CompletedTask;
            });

            await RunTest("RateLimitBackpressure_PlainThrottle_IsBackpressure", () =>
            {
                DateTime now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
                AssertTrue(AdmiralService.IsTransientRateLimitBackpressure("API Error: 429 Too Many Requests", now), "a bare 429");
                AssertTrue(AdmiralService.IsTransientRateLimitBackpressure("rate_limit_error: please slow down", now), "a typed rate limit");
                AssertTrue(AdmiralService.IsTransientRateLimitBackpressure("HTTP 429 rate limited; retry-after: 30", now), "a short published wait");
                AssertTrue(AdmiralService.IsTransientRateLimitBackpressure("overloaded_error: Overloaded", now), "an overload");
                return Task.CompletedTask;
            });

            await RunTest("RateLimitBackpressure_SpentAllowanceOrLongWait_IsNotBackpressure", () =>
            {
                DateTime now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
                AssertFalse(AdmiralService.IsTransientRateLimitBackpressure("429 insufficient_quota: You exceeded your current quota", now), "a spent quota");
                AssertFalse(AdmiralService.IsTransientRateLimitBackpressure("You've hit your usage limit for Codex", now), "a usage limit");
                AssertFalse(AdmiralService.IsTransientRateLimitBackpressure("429 rate limited; retry-after: 3600", now), "a wait longer than the backpressure ceiling");
                AssertFalse(AdmiralService.IsTransientRateLimitBackpressure("Daily spend limit of $50.00 reached for this user.", now), "an account spend cap");
                AssertFalse(AdmiralService.IsTransientRateLimitBackpressure("process exited with code 1", now), "an ordinary crash");
                AssertFalse(AdmiralService.IsTransientRateLimitBackpressure(null, now), "no reason");
                return Task.CompletedTask;
            });
        }
    }
}

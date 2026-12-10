namespace Armada.Runtimes.Tools
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Performs a single exact string replacement in a file.
    /// Normalizes content to LF for matching, then preserves original line endings on write.
    /// </summary>
    public class EditFileTool : IToolExecutor
    {
        #region Public-Members

        /// <summary>
        /// The unique name of this tool.
        /// </summary>
        public string Name => "edit_file";

        /// <summary>
        /// A human-readable description of what this tool does.
        /// </summary>
        public string Description => "Performs an exact string replacement in a file. Finds old_string and replaces it with new_string. "
            + "Returns an error if old_string is empty, is not found, or matches multiple locations (ambiguous).";

        /// <summary>
        /// The JSON Schema object describing the tool's input parameters.
        /// </summary>
        public object ParametersSchema => new
        {
            type = "object",
            properties = new
            {
                file_path = new
                {
                    type = "string",
                    description = "The absolute path to the file to edit."
                },
                old_string = new
                {
                    type = "string",
                    description = "The exact string to find and replace, as it appears in the file (without the line numbers read_file shows)."
                },
                new_string = new
                {
                    type = "string",
                    description = "The replacement string."
                }
            },
            required = new[] { "file_path", "old_string", "new_string" }
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Executes the edit_file tool.
        /// </summary>
        /// <param name="toolCallId">The unique identifier for this tool call.</param>
        /// <param name="argumentsJson">The parsed JSON arguments containing file_path, old_string, and new_string.</param>
        /// <param name="workingDirectory">The current working directory for resolving relative paths.</param>
        /// <param name="cancellationToken">A token to cancel the operation.</param>
        /// <returns>A <see cref="ToolResult"/> containing the edit result or error details.</returns>
        public async Task<ToolResult> ExecuteAsync(string toolCallId, string argumentsJson, string workingDirectory, CancellationToken cancellationToken)
        {
            using CancellationTokenSource timeoutSource = ToolExecution.CreateTimeoutSource(cancellationToken);
            CancellationToken operationToken = timeoutSource.Token;
            try
            {
                EditFileArguments request = ToolArgumentParser.Parse<EditFileArguments>(argumentsJson);
                string filePath = request.FilePath ?? throw new ArgumentException("Required parameter 'file_path' is missing or not a string.");
                string oldString = request.OldString ?? throw new ArgumentException("Required parameter 'old_string' is missing or not a string.");
                string newString = request.NewString ?? throw new ArgumentException("Required parameter 'new_string' is missing or not a string.");
                ToolExecution.EnsureInputSize(oldString, "old_string");
                ToolExecution.EnsureInputSize(newString, "new_string");
                string resolvedPath = ResolvePath(filePath, workingDirectory);

                if (!File.Exists(resolvedPath))
                {
                    return new ToolResult
                    {
                        ToolCallId = toolCallId,
                        Success = false,
                        Content = JsonSerializer.Serialize(new { success = false, error = "file_not_found", message = $"File not found: {resolvedPath}" })
                    };
                }

                TextFileSnapshot snapshot = await ToolExecution.ReadTextFileWithEncodingAsync(resolvedPath, operationToken).ConfigureAwait(false);
                string originalContent = snapshot.Content;
                string lineEnding = DetectLineEnding(originalContent);
                string lfContent = ExactTextMatch.NormalizeLineEndings(originalContent);
                string lfOldString = ExactTextMatch.NormalizeLineEndings(oldString);
                string lfNewString = ExactTextMatch.NormalizeLineEndings(newString);

                if (lfOldString.Length == 0)
                {
                    return new ToolResult
                    {
                        ToolCallId = toolCallId,
                        Success = false,
                        Content = JsonSerializer.Serialize(new
                        {
                            success = false,
                            error = "empty_old_string",
                            message = "old_string must not be empty; include the text to replace."
                        })
                    };
                }

                ExactTextMatch match = ExactTextMatch.Find(lfContent, lfOldString, operationToken);

                if (match.MatchCount == 0)
                {
                    if (LineNumberPrefix.OldStringHasPrefixes(lfContent, lfOldString))
                    {
                        return new ToolResult
                        {
                            ToolCallId = toolCallId,
                            Success = false,
                            Content = JsonSerializer.Serialize(new { success = false, error = LineNumberPrefix.ErrorCode, message = LineNumberPrefix.Message("old_string") })
                        };
                    }

                    return new ToolResult
                    {
                        ToolCallId = toolCallId,
                        Success = false,
                        Content = JsonSerializer.Serialize(new
                        {
                            success = false,
                            error = "old_string_not_found",
                            message = "The specified old_string was not found in the file.",
                            file_path = resolvedPath
                        })
                    };
                }

                if (!match.IsUnique)
                {
                    return new ToolResult
                    {
                        ToolCallId = toolCallId,
                        Success = false,
                        Content = JsonSerializer.Serialize(new
                        {
                            success = false,
                            error = "ambiguous_match",
                            details = new
                            {
                                match_count = match.MatchCount,
                                candidate_line_numbers = match.CandidateLineNumbers,
                                candidates_not_listed = match.MatchCount - match.CandidateLineNumbers.Count,
                                suggestion = "Provide more surrounding context in old_string to uniquely identify the target location."
                            }
                        })
                    };
                }

                if (LineNumberPrefix.NewTextHasPrefixes(lfContent, lfNewString))
                {
                    return new ToolResult
                    {
                        ToolCallId = toolCallId,
                        Success = false,
                        Content = JsonSerializer.Serialize(new { success = false, error = LineNumberPrefix.ErrorCode, message = LineNumberPrefix.Message("new_string") })
                    };
                }

                string lfResult = ExactTextMatch.Replace(lfContent, match.FirstPosition, lfOldString.Length, lfNewString);

                string outputContent = lfResult.Replace("\n", lineEnding);
                ToolExecution.EnsureInputSize(outputContent, "result");
                await ToolExecution.AtomicWriteTextFileAsync(resolvedPath, outputContent, snapshot.Encoding, operationToken).ConfigureAwait(false);

                int newLineCount = lfResult.Split('\n').Length;

                return new ToolResult
                {
                    ToolCallId = toolCallId,
                    Success = true,
                    Content = JsonSerializer.Serialize(new
                    {
                        success = true,
                        file_path = resolvedPath,
                        edits_applied = 1,
                        new_line_count = newLineCount
                    })
                };
            }
            catch (OperationCanceledException)
            {
                return ToolExecution.Cancelled(toolCallId, cancellationToken);
            }
            catch (Exception ex)
            {
                return new ToolResult
                {
                    ToolCallId = toolCallId,
                    Success = false,
                    Content = JsonSerializer.Serialize(new { success = false, error = "edit_error", message = ex.Message })
                };
            }
        }

        #endregion

        #region Private-Methods

        private string DetectLineEnding(string content)
        {
            int crlfIndex = content.IndexOf("\r\n", StringComparison.Ordinal);
            int lfIndex = content.IndexOf("\n", StringComparison.Ordinal);
            int crIndex = content.IndexOf("\r", StringComparison.Ordinal);

            if (crlfIndex >= 0 && (crlfIndex <= lfIndex || lfIndex < 0))
            {
                return "\r\n";
            }

            if (lfIndex >= 0)
            {
                return "\n";
            }

            if (crIndex >= 0)
            {
                return "\r";
            }

            return Environment.NewLine;
        }

        private sealed class EditFileArguments
        {
            [JsonPropertyName("file_path")]
            public string? FilePath { get; set; }
            [JsonPropertyName("old_string")]
            public string? OldString { get; set; }
            [JsonPropertyName("new_string")]
            public string? NewString { get; set; }
        }

        private string ResolvePath(string filePath, string workingDirectory)
        {
            return WorkspacePathPolicy.ResolvePath(filePath, workingDirectory);
        }

        #endregion
    }
}

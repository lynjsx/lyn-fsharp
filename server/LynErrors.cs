namespace LynServer;

public static class LynErrors
{
    public sealed class CompileError : Exception
    {
        public string File { get; }
        public int Line { get; }
        public int Column { get; }

        /// <summary>Each mistake for itself, when the C# compiler found several (the message has them all, a line each).</summary>
        public IReadOnlyList<CompileError> All { get; }

        public CompileError(string message, string? file = null, int line = 1, int column = 1)
            : base(message)
        {
            File = string.IsNullOrEmpty(file) ? "<eval>" : file;
            Line = Math.Max(1, line);
            Column = Math.Max(1, column);
            All = new[] { this };
        }

        private CompileError(List<CompileError> all) : base(string.Join("\n", all))
        {
            (File, Line, Column, All) = (all[0].File, all[0].Line, all[0].Column, all);
        }

        /// <summary>One error for these mistakes; at the first one's place.</summary>
        internal static CompileError Of(List<CompileError> all) => all.Count == 1 ? all[0] : new CompileError(all);

        public override string ToString() => All.Count > 1 ? Message : $"{File}:{Line}:{Column}: {Message}";
    }

    public sealed class HttpError : Exception
    {
        public int Status { get; }
        public new Dictionary<string, object?>? Data { get; }

        /// <summary>For a 429: the seconds until the client may try again (the Retry-After header).</summary>
        public int? RetryAfter { get; init; }

        public HttpError(string message, int status = 400, Dictionary<string, object?>? data = null)
            : base(message)
        {
            Status = status;
            Data = data;
        }
    }

    public sealed class ValidationError : Exception
    {
        public int Status => 422;
        public Dictionary<string, string> Errors { get; }

        public ValidationError(Dictionary<string, string> errors, string? message = null)
            : base(message ?? FirstMessage(errors))
        {
            Errors = new Dictionary<string, string>(errors, StringComparer.Ordinal);
        }

        private static string FirstMessage(Dictionary<string, string> errors)
        {
            foreach (var kv in errors)
                return kv.Value;
            return "Validation failed";
        }
    }
}

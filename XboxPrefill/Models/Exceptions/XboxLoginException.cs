#nullable enable annotations

namespace XboxPrefill.Models.Exceptions
{
    public sealed class XboxLoginException : Exception
    {
        public XboxLoginException(string message) : base(message)
        {

        }

        public XboxLoginException()
        {
        }

        public XboxLoginException(string message, Exception innerException) : base(message, innerException)
        {
        }

        public XboxLoginException(string message, string? refusedAccessToken) : base(message)
        {
            RefusedAccessToken = refusedAccessToken;
        }

        /// <summary>
        /// The whole authorization header of the request Xbox Live refused, to tell a late refusal from one of the
        /// current tokens. Null when no request was refused. Never logged or sent.
        /// </summary>
        public string? RefusedAccessToken { get; }
    }
}
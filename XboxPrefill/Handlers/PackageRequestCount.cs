#nullable enable annotations

namespace XboxPrefill.Handlers
{
    /// <summary>
    /// Counts the package requests of one command. A 403 can be about one game, so only a command whose every
    /// package request was answered 403 with an error of Xbox itself counts as a refused sign-in.
    /// </summary>
    public sealed class PackageRequestCount
    {
        public int Sent { get; set; }

        public int Forbidden { get; set; }

        /// <summary>The authorization header of the last request counted in <see cref="Forbidden"/>. Never logged or sent.</summary>
        public string? RefusedAccessToken { get; set; }

        public void ThrowIfAllForbidden()
        {
            if (Forbidden > 0 && Forbidden == Sent)
            {
                throw new XboxLoginException("Xbox package authorization was rejected. Log in again.", RefusedAccessToken);
            }
        }
    }
}

namespace XboxPrefill.Models.Exceptions
{
    /// <summary>
    /// The LANCache gave back nothing for a game's content requests, which almost always means the cache-domain group
    /// covering the content host is not enabled. Its own type, because the per-game catch also sees the
    /// <see cref="TimeoutException"/>s of the Xbox Live services and must report only this one as that cause.
    /// </summary>
    public sealed class CacheDomainMissingException : TimeoutException
    {
        public CacheDomainMissingException(string message) : base(message)
        {
        }

        public CacheDomainMissingException()
        {
        }

        public CacheDomainMissingException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}

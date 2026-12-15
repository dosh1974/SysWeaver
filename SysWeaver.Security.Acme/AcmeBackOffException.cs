using System;

namespace SysWeaver.Security
{
    /// <summary>
    /// Thrown by <see cref="AcmeCertificateProvider.GetCert"/> while it's backing off after a failed attempt to get a new certificate
    /// (the certificate authority isn't contacted until <see cref="RetryAt"/>).
    /// </summary>
    public sealed class AcmeBackOffException : Exception
    {
        /// <summary>
        /// Create the exception.
        /// </summary>
        /// <param name="domainName">The domain name of the certificate.</param>
        /// <param name="retryAt">When the next attempt will be made (UTC).</param>
        /// <param name="lastFailure">The message of the last failure, if known.</param>
        public AcmeBackOffException(String domainName, DateTime retryAt, String lastFailure)
            : base($"Not ordering a new certificate for \"{domainName}\" until {retryAt:o}" + (String.IsNullOrEmpty(lastFailure) ? "" : (", the last attempt failed: " + lastFailure)))
        {
            RetryAt = retryAt;
        }

        /// <summary>
        /// When the next attempt will be made (UTC).
        /// </summary>
        public readonly DateTime RetryAt;
    }
}

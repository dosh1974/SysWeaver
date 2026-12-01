using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Tpm2Lib;

namespace SysWeaver
{
    /// <summary>
    /// Seal / unseal small secrets using a TPM 2.0 (via TSS.Net).
    /// </summary>
    /// <remarks>
    /// The secret is stored in a TPM "sealed data object" (keyed hash object) under the storage primary key (an ECC P-256 key derived from the owner hierarchy seed).
    /// The primary key is re-created on demand (same template => same key, as long as the TPM isn't cleared), so nothing is persisted in the TPM.
    /// No PCR policy is used, so firmware / OS updates doesn't affect unsealing.
    /// Sealed format: [PublicLength:2 (big endian)][TpmPublic][TpmPrivate].
    /// </remarks>
    static class TpmSealer
    {
        static readonly TpmPublic PrimaryTemplate = new TpmPublic(TpmAlgId.Sha256,
            ObjectAttr.Restricted | ObjectAttr.Decrypt | ObjectAttr.FixedTPM | ObjectAttr.FixedParent | ObjectAttr.SensitiveDataOrigin | ObjectAttr.UserWithAuth | ObjectAttr.NoDA,
            null,
            new EccParms(new SymDefObject(TpmAlgId.Aes, 128, TpmAlgId.Cfb), new NullAsymScheme(), EccCurve.TpmEccNistP256, new NullKdfScheme()),
            new EccPoint());

        static readonly TpmPublic SealTemplate = new TpmPublic(TpmAlgId.Sha256,
            ObjectAttr.FixedTPM | ObjectAttr.FixedParent | ObjectAttr.UserWithAuth | ObjectAttr.NoDA,
            null,
            new KeyedhashParms(new NullSchemeKeyedhash()),
            new Tpm2bDigestKeyedhash());

        static TpmHandle CreatePrimary(Tpm2 tpm)
            => tpm.CreatePrimary(TpmRh.Owner, new SensitiveCreate(), PrimaryTemplate, null, Array.Empty<PcrSelection>(), out _, out _, out _, out _);

        /// <summary>
        /// Seal a secret.
        /// </summary>
        /// <param name="device">A connected TPM device (will be disposed)</param>
        /// <param name="secret">The secret (max 128 bytes)</param>
        /// <returns>The sealed data</returns>
        public static byte[] Seal(Tpm2Device device, ReadOnlySpan<byte> secret)
        {
            using var tpm = new Tpm2(device);
            var primary = CreatePrimary(tpm);
            try
            {
                var priv = tpm.Create(primary, new SensitiveCreate(null, secret.ToArray()), SealTemplate, null, Array.Empty<PcrSelection>(), out var pub, out _, out _, out _);
                var pubData = pub.GetTpmRepresentation();
                var privData = priv.GetTpmRepresentation();
                var res = new byte[2 + pubData.Length + privData.Length];
                BinaryPrimitives.WriteUInt16BigEndian(res, (ushort)pubData.Length);
                pubData.CopyTo(res, 2);
                privData.CopyTo(res, 2 + pubData.Length);
                return res;
            }
            finally
            {
                tpm.FlushContext(primary);
            }
        }

        /// <summary>
        /// Unseal a secret.
        /// </summary>
        /// <param name="device">A connected TPM device (will be disposed)</param>
        /// <param name="sealedData">The sealed data, as returned by <see cref="Seal(Tpm2Device, ReadOnlySpan{byte})"/></param>
        /// <returns>The secret</returns>
        public static byte[] Unseal(Tpm2Device device, ReadOnlySpan<byte> sealedData)
        {
            if (sealedData.Length < 2)
                throw new CryptographicException("TPM sealed data is too short");
            int pubLen = BinaryPrimitives.ReadUInt16BigEndian(sealedData);
            if (sealedData.Length < 2 + pubLen + 2)
                throw new CryptographicException("TPM sealed data is too short");
            var pub = Marshaller.FromTpmRepresentation<TpmPublic>(sealedData.Slice(2, pubLen).ToArray());
            var priv = Marshaller.FromTpmRepresentation<TpmPrivate>(sealedData.Slice(2 + pubLen).ToArray());
            using var tpm = new Tpm2(device);
            var primary = CreatePrimary(tpm);
            try
            {
                var h = tpm.Load(primary, priv, pub);
                try
                {
                    return tpm.Unseal(h);
                }
                finally
                {
                    tpm.FlushContext(h);
                }
            }
            finally
            {
                tpm.FlushContext(primary);
            }
        }
    }
}

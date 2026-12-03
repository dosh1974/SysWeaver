using System;
using System.Globalization;

namespace SysWeaver.Auth
{
    public sealed partial class SimpleAuthorizer
    {
        /// <summary>
        /// When and by whom a stored user or an API key was created, stored with it (the audit log has it too, but it's pruned and only kept when an audit service runs).
        /// Stored as "ticks|createdBy|createdByIp|acceptedIp" (each text part escaped with <see cref="Uri.EscapeDataString(string)"/>, so it has no ':' or '|'),
        /// trailing empty parts are left out: a record without a creator is just the ticks (the format of older versions, which read the ticks only).
        /// </summary>
        sealed class CreationInfo
        {
            /// <summary>
            /// When it was created (UTC), null if unknown (created before it was recorded)
            /// </summary>
            public DateTime? Time;

            /// <summary>
            /// The name of the user that created it (added the user or the API key, or created the invitation), null if unknown (ex: created by code)
            /// </summary>
            public String By;

            /// <summary>
            /// The client address of the user that created it (when adding the user or the API key, or creating the invitation), null if unknown
            /// </summary>
            public String ByIp;

            /// <summary>
            /// The client address of the invited person when the invitation was accepted, null if the user wasn't invited (or unknown)
            /// </summary>
            public String AcceptedIp;

            /// <summary>
            /// The longest client address that is kept (a longer value isn't an address)
            /// </summary>
            const int MaxIpLength = 64;

            /// <summary>
            /// A client address to keep: trimmed, null if empty or too long
            /// </summary>
            static String CleanIp(String ip)
            {
                ip = ip?.Trim();
                return String.IsNullOrEmpty(ip) || (ip.Length > MaxIpLength) ? null : ip;
            }

            /// <summary>
            /// Created now by the caller of a web api (its user name and client address, when known)
            /// </summary>
            /// <param name="context">The caller, may be null (ex: a call from code)</param>
            /// <returns>The creation info</returns>
            public static CreationInfo Now(IAuthorizedRequest context)
                => new CreationInfo
                {
                    Time = DateTime.UtcNow,
                    By = NullIfEmpty(context?.CallerAuth?.Username),
                    ByIp = CleanIp(context?.CallerIp),
                };

            /// <summary>
            /// Created now from an invitation: by the creator of the invitation (and its address), accepted from the address of the caller
            /// </summary>
            /// <param name="createdBy">The name of the user that created the invitation, may be null</param>
            /// <param name="createdByIp">The address of the user that created the invitation, may be null</param>
            /// <param name="context">The caller that accepted the invitation, may be null</param>
            /// <returns>The creation info</returns>
            public static CreationInfo Invited(String createdBy, String createdByIp, IAuthorizedRequest context)
                => new CreationInfo
                {
                    Time = DateTime.UtcNow,
                    By = NullIfEmpty(createdBy),
                    ByIp = CleanIp(createdByIp),
                    AcceptedIp = CleanIp(context?.CallerIp),
                };

            static String Esc(String s) => String.IsNullOrEmpty(s) ? "" : Uri.EscapeDataString(s);

            static String Unesc(String s)
            {
                if (String.IsNullOrEmpty(s))
                    return null;
                try
                {
                    return Uri.UnescapeDataString(s);
                }
                catch
                {
                    return null;
                }
            }

            /// <summary>
            /// The stored text: "ticks|createdBy|createdByIp|acceptedIp" (trailing empty parts left out, "" when nothing is known)
            /// </summary>
            /// <returns>The text (no ':' or '|' in a part)</returns>
            public String Format()
            {
                var p = new[] { Time.HasValue ? Time.Value.Ticks.ToString(CultureInfo.InvariantCulture) : "", Esc(By), Esc(ByIp), Esc(AcceptedIp) };
                var n = p.Length;
                while ((n > 1) && (p[n - 1].Length == 0))
                    --n;
                return String.Join('|', p, 0, n);
            }

            /// <summary>
            /// Read a stored text (see <see cref="Format"/>), an older value with only the ticks is read too
            /// </summary>
            /// <param name="s">The stored text</param>
            /// <returns>The creation info, null if the text isn't one (ex: empty, or the ticks aren't a number)</returns>
            public static CreationInfo TryParse(String s)
            {
                if (String.IsNullOrEmpty(s))
                    return null;
                var p = s.Split('|');
                DateTime? time = null;
                if (p[0].Length > 0)
                {
                    if (!long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || (ticks <= 0) || (ticks > DateTime.MaxValue.Ticks))
                        return null;
                    time = new DateTime(ticks, DateTimeKind.Utc);
                }
                else if (p.Length == 1)
                    return null;
                return new CreationInfo
                {
                    Time = time,
                    By = p.Length > 1 ? Unesc(p[1]) : null,
                    ByIp = p.Length > 2 ? CleanIp(Unesc(p[2])) : null,
                    AcceptedIp = p.Length > 3 ? CleanIp(Unesc(p[3])) : null,
                };
            }
        }
    }
}

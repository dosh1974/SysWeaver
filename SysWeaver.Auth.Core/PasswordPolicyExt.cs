using System;
using System.Collections.Generic;

namespace SysWeaver.Auth
{
    /// <summary>
    /// Extensions for <see cref="PasswordPolicy"/>.
    /// </summary>
    public static class PasswordPolicyExt
    {
        /// <summary>
        /// Returns a new policy with the lowest common restriction of two policies: the smallest minimum length, the largest maximum length and only the character class requirements that both have.
        /// </summary>
        /// <param name="a">The first policy</param>
        /// <param name="b">The second policy</param>
        /// <returns>A new policy</returns>
        public static PasswordPolicy Min(this PasswordPolicy a, PasswordPolicy b)
        {
            return new PasswordPolicy
            {
                MinLength = Math.Min(a.MinLength, b.MinLength),
                MaxLength = Math.Max(a.MaxLength, b.MaxLength),
                MixedCase = a.MixedCase & b.MixedCase,
                MixedNumerical = a.MixedNumerical & b.MixedNumerical,
                MixedSpecial = a.MixedSpecial & b.MixedSpecial,
            };
        }


        /// <summary>
        /// Returns a new policy with the lowest common restriction: the smallest minimum length, the largest maximum length and only the character class requirements that all have.
        /// </summary>
        /// <param name="policies">The policies, an empty sequence gives a new default <see cref="PasswordPolicy"/></param>
        /// <returns>A policy with the lowest common restriction of the inputs</returns>
        public static PasswordPolicy Min(IEnumerable<PasswordPolicy> policies)
        {
            int min = int.MaxValue;
            int max = int.MinValue;
            bool cs = true;
            bool num = true;
            bool sp = true;
            bool any = false;
            foreach (var p in policies)
            {
                any = true;
                min = Math.Min(min, p.MinLength);
                max = Math.Max(max, p.MaxLength);
                cs &= p.MixedCase;
                num &= p.MixedNumerical;
                sp &= p.MixedSpecial;
            }
            if (!any)
                return new PasswordPolicy();
            return new PasswordPolicy
            {
                MinLength = min,
                MaxLength = max,
                MixedCase = cs,
                MixedNumerical = num,
                MixedSpecial = sp,
            };
        }

        /// <summary>
        /// Get a human readable description of the rules of a password policy, ex: "Password must be 12 to 128 characters, with both upper and lower case letters and at least one number."
        /// </summary>
        /// <param name="policy">The policy</param>
        /// <returns>The description</returns>
        public static String Describe(this PasswordPolicy policy)
        {
            var minLen = Math.Max(1, policy.MinLength);
            var maxLen = Math.Clamp(policy.MaxLength, minLen, 128);
            var parts = new List<String>();
            if (policy.MixedCase)
                parts.Add("both upper and lower case letters");
            else if (policy.MixedNumerical || policy.MixedSpecial)
                parts.Add("at least one letter");
            if (policy.MixedNumerical)
                parts.Add("at least one number");
            if (policy.MixedSpecial)
                parts.Add("at least one special character (not a letter or number)");
            var s = String.Concat("Password must be ", minLen.ToString(), " to ", maxLen.ToString(), " characters");
            if (parts.Count > 0)
                s = String.Concat(s, ", with ", String.Join(" and ", parts));
            return s + ".";
        }

        /// <summary>
        /// Get a human readable description of a password status, ex: "Password is too short (min 12 characters)!".
        /// </summary>
        /// <param name="status">The status</param>
        /// <param name="policy">The policy that was used</param>
        /// <returns>The description</returns>
        public static String Describe(this PasswordStatus status, PasswordPolicy policy) => status switch
        {
            PasswordStatus.Ok => "Password is ok.",
            PasswordStatus.TooShort => String.Concat("Password is too short (min ", Math.Max(1, policy.MinLength).ToString(), " characters)!"),
            PasswordStatus.TooLong => String.Concat("Password is too long (max ", Math.Clamp(policy.MaxLength, Math.Max(1, policy.MinLength), 128).ToString(), " characters)!"),
            PasswordStatus.NeedLetter => "Password must contain a letter!",
            PasswordStatus.NeedUpperCase => "Password must contain an upper case letter!",
            PasswordStatus.NeedLowerCase => "Password must contain a lower case letter!",
            PasswordStatus.NeedNumber => "Password must contain a number!",
            PasswordStatus.NeedSpecial => "Password must contain a special character (not a letter or number)!",
            _ => "Password is invalid!",
        };

        /// <summary>
        /// Check a password against a password policy
        /// </summary>
        /// <param name="policy">The policy</param>
        /// <param name="password">The password, null is treated as too short</param>
        /// <returns>The status of the password, the first failing requirement is reported in the order: length, letter, case, number, special</returns>
        public static PasswordStatus Check(this PasswordPolicy policy, String password)
        {
            if (password == null)
                return PasswordStatus.TooShort;
            var minLen = policy.MinLength;
            if (minLen < 1)
                minLen = 1;
            var pl = password.Length;
            if (pl < minLen)
                return PasswordStatus.TooShort;
            var maxLen = policy.MaxLength;
            if (maxLen < minLen)
                maxLen = minLen;
            if (maxLen > 128)
                maxLen = 128;
            if (pl > maxLen)
                return PasswordStatus.TooLong;
            bool letter = false;
            bool lowerCase = false;
            bool upperCase = false;
            bool numeric = false;
            bool special = false;
            for (int i = 0; i < pl; ++ i)
            {
                var c = password[i];
                if (Char.IsLetter(c))
                {
                    letter = true;
                    bool l = Char.ToLower(c) == c;
                    bool u = Char.ToUpper(c) == c;
                    if (l != u)
                    {
                        lowerCase |= l;
                        upperCase |= u;
                    }
                    continue;
                }
                if (Char.IsNumber(c))
                {
                    numeric = true;
                    continue;
                }
                special = true;
            }
            bool needLetter = policy.MixedSpecial | policy.MixedNumerical;
            if (needLetter && (!letter))
                return PasswordStatus.NeedLetter;
            if (policy.MixedCase)
                if (!(lowerCase & upperCase))
                    return lowerCase ? PasswordStatus.NeedUpperCase : PasswordStatus.NeedLowerCase;
            if (policy.MixedNumerical)
                if (!numeric)
                    return PasswordStatus.NeedNumber;
            if (policy.MixedSpecial)
                if (!special)
                    return PasswordStatus.NeedSpecial;
            return PasswordStatus.Ok;
        }


    }

}

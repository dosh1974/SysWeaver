using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SysWeaver.AI
{
    /// <summary>
    /// The number formats (precision) of the weights in model files, and the formats that a GPU doesn't run natively
    /// </summary>
    public static partial class ComfyWeights
    {
        /// <summary>
        /// NVIDIA's 4 bit floating point format, only native on Blackwell GPU's (ex: GeForce RTX 50) and slow on others
        /// </summary>
        public const String NvFp4 = "NVFP4";

        /// <summary>
        /// 4 bit floating point (ex: the "svdq-fp4" files), needs the same GPU's as <see cref="NvFp4"/>
        /// </summary>
        public const String Fp4 = "FP4";

        //  Ex: "flux-2-klein-9b-nvfp4", "qwen_3_8b_fp8mixed", "umt5_xxl_fp8_e4m3fn_scaled" (not the end of another word)
        [GeneratedRegex(@"(?<![a-z])(?:nvfp4|mxfp[468]|nf4|b?fp?(?:4|8|16|32|64)|u?int[48])(?!\d)", RegexOptions.IgnoreCase)]
        private static partial Regex FormatRegex();

        //  Ex: "model-Q4_K_M.gguf", "model-IQ3_XS.gguf"
        [GeneratedRegex(@"(?<![a-z0-9])i?q\d+(?:_[a-z0-9]{1,3})*(?![a-z0-9])", RegexOptions.IgnoreCase)]
        private static partial Regex GgufRegex();

        /// <summary>
        /// Get the formats that model files say that they have in their names
        /// </summary>
        /// <param name="names">The file names, or the values of a loader's "weight_dtype"</param>
        /// <returns>The formats in upper case without duplicates, the smallest first, ex: "NVFP4", "INT8", "BF16". A name without a format adds nothing</returns>
        public static IReadOnlyList<String> Of(IEnumerable<String> names)
        {
            var res = new List<String>();
            void Add(String format)
            {
                format = format.ToUpperInvariant();
                //  "f16" (GGUF) is "fp16"
                if (format[0] == 'F' && format[1] != 'P')
                    format = "FP" + format[1..];
                if (!res.Contains(format))
                    res.Add(format);
            }
            foreach (var name in names ?? [])
            {
                if (String.IsNullOrEmpty(name))
                    continue;
                //  Not the folder
                var file = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
                foreach (Match m in FormatRegex().Matches(file))
                    Add(m.Value);
                if (file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                    foreach (Match m in GgufRegex().Matches(file))
                        Add(m.Value);
            }
            return res.OrderBy(Bits).ThenBy(x => x, StringComparer.Ordinal).ToArray();
        }

        /// <summary>
        /// The bits of a format, ex: 4 for "NVFP4" and "Q4_K_M"
        /// </summary>
        static int Bits(String format)
        {
            var i = format.StartsWith("NV", StringComparison.Ordinal) ? 4 : format.AsSpan().IndexOfAnyInRange('0', '9');
            var e = i;
            while ((e < format.Length) && Char.IsAsciiDigit(format[e]))
                ++e;
            return int.TryParse(format.AsSpan(i, e - i), out var bits) ? bits : 0;
        }

        //  GeForce RTX 5050 - 5090 and later (not the workstation cards RTX 5000 and "RTX 5000 Ada"), the Blackwell workstation and data center GPU's
        [GeneratedRegex(@"RTX\s*[5-9]0[5-9]0(?!\d)|Blackwell|\bG?B[123]00\b|\bGB10\b", RegexOptions.IgnoreCase)]
        private static partial Regex Fp4GpuRegex();

        /// <summary>
        /// Get the formats that a device doesn't run natively: the models work, but slower and with more memory than on a device that does
        /// </summary>
        /// <param name="device">The name of the device, ex: "cuda:0 NVIDIA GeForce RTX 4090 Laptop GPU : cudaMallocAsync"</param>
        /// <returns>The formats, empty if all are native or if the device isn't known</returns>
        public static String[] NotNative(String device)
            => String.IsNullOrWhiteSpace(device) || Fp4GpuRegex().IsMatch(device) ? [] : [NvFp4, Fp4];
    }
}

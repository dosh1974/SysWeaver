using System;

namespace SysWeaver.Media
{
    /// <summary>
    /// Small logistic regression models over the <see cref="AudioAnalysis.Descriptor"/> (standardized), trained on a tagged music library.
    /// </summary>
    public static partial class AudioModels
    {
        /// <summary>A logistic regression model</summary>
        public sealed class Model
        {
            /// <summary>Create a model</summary>
            /// <param name="names">The descriptor names used</param>
            /// <param name="mean">The mean of each descriptor (training set)</param>
            /// <param name="std">The standard deviation of each descriptor (training set)</param>
            /// <param name="weights">The weight of each standardized descriptor</param>
            /// <param name="bias">The bias</param>
            public Model(String[] names, float[] mean, float[] std, float[] weights, float bias)
            {
                Names = names;
                Mean = mean;
                Std = std;
                Weights = weights;
                Bias = bias;
                var idx = new int[names.Length];
                for (int i = 0; i < names.Length; ++i)
                    idx[i] = AudioAnalysis.DescriptorIndex(names[i]);
                Index = idx;
            }

            /// <summary>The descriptor names used</summary>
            public readonly String[] Names;
            /// <summary>The mean of each descriptor</summary>
            public readonly float[] Mean;
            /// <summary>The standard deviation of each descriptor</summary>
            public readonly float[] Std;
            /// <summary>The weights</summary>
            public readonly float[] Weights;
            /// <summary>The bias</summary>
            public readonly float Bias;
            readonly int[] Index;

            /// <summary>The probability for a descriptor vector</summary>
            public double Predict(ReadOnlySpan<float> descriptor)
            {
                double s = Bias;
                var idx = Index;
                for (int i = 0; i < idx.Length; ++i)
                {
                    var k = idx[i];
                    if (k < 0)
                        continue;
                    //  Clamp outliers (ex: a short sound effect is far outside of the music the models are trained on)
                    var z = Math.Clamp((descriptor[k] - Mean[i]) / Std[i], -4.0, 4.0);
                    s += Weights[i] * z;
                }
                return 1.0 / (1.0 + Math.Exp(-s));
            }
        }

        /// <summary>Set the probabilities of an analysis</summary>
        public static void Apply(AudioAnalysis a)
        {
            var d = a.Descriptor;
            a.PVocal = Vocal?.Predict(d) ?? 0.5;
            a.PFemale = Female?.Predict(d) ?? 0.5;
            a.PModern = Modern?.Predict(d) ?? 0.5;
        }
    }
}

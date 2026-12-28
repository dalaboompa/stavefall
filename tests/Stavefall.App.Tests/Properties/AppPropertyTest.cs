using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Xunit.Sdk;

namespace Stavefall.App.Tests.Properties;

/// <summary>
/// Deterministic, zero-dependency 64-bit Xoshiro256** / SplitMix64 PRNG for App property tests.
/// </summary>
internal sealed class AppDeterministicRng
{
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;

    public AppDeterministicRng(int seed)
    {
        ulong z = unchecked((ulong)(long)seed);
        if (z == 0UL)
        {
            z = 0x9E3779B97F4A7C15UL;
        }

        _s0 = SplitMix64(ref z);
        _s1 = SplitMix64(ref z);
        _s2 = SplitMix64(ref z);
        _s3 = SplitMix64(ref z);
    }

    public ulong NextUInt64()
    {
        ulong result = RotateLeft(_s1 * 5UL, 7) * 9UL;
        ulong t = _s1 << 17;
        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = RotateLeft(_s3, 45);
        return result;
    }

    public int NextInt(int minInclusive, int maxInclusive)
    {
        if (minInclusive >= maxInclusive)
        {
            return minInclusive;
        }

        ulong span = (ulong)((long)maxInclusive - minInclusive) + 1UL;
        return span == 0UL ? unchecked((int)NextUInt64()) : unchecked((int)(minInclusive + (long)(NextUInt64() % span)));
    }

    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    public double NextDouble(double minInclusive, double maxInclusive)
        => minInclusive + ((maxInclusive - minInclusive) * NextDouble());

    public bool NextBool(double trueProbability = 0.5) => NextDouble() < trueProbability;

    public byte NextByte() => (byte)(NextUInt64() & 0xFFUL);

    private static ulong SplitMix64(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong RotateLeft(ulong x, int k) => (x << k) | (x >> (64 - k));
}

internal sealed class AppGen<T>
{
    public AppGen(Func<AppDeterministicRng, int, T> sample, Func<T, IEnumerable<T>>? shrink = null, Func<T, string>? format = null)
    {
        Sample = sample;
        Shrink = shrink ?? NoShrink;
        Format = format ?? DefaultFormat;
    }

    public Func<AppDeterministicRng, int, T> Sample
    {
        get;
    }

    public Func<T, IEnumerable<T>> Shrink
    {
        get;
    }

    public Func<T, string> Format
    {
        get;
    }

    private static IEnumerable<T> NoShrink(T _) => [];

    private static string DefaultFormat(T value)
        => value switch
        {
            null => "<null>",
            string s => $"\"{s}\"",
            Array a => $"{a.GetType().GetElementType()?.Name}[{a.Length}]",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? value.ToString() ?? string.Empty
        };
}

internal static class AppGen
{
    public static AppGen<int> Int(int minInclusive, int maxInclusive)
        => new(
            (rng, _) => rng.NextInt(minInclusive, maxInclusive),
            value => ShrinkInt(value, minInclusive, maxInclusive));

    public static AppGen<double> Double(double minInclusive, double maxInclusive, bool includeSpecials = false)
        => new(
            (rng, _) =>
            {
                if (includeSpecials)
                {
                    int special = rng.NextInt(0, 19);
                    if (special == 0)
                    {
                        return double.NaN;
                    }

                    if (special == 1)
                    {
                        return double.PositiveInfinity;
                    }

                    if (special == 2)
                    {
                        return double.NegativeInfinity;
                    }
                }

                return rng.NextDouble(minInclusive, maxInclusive);
            },
            value => double.IsFinite(value) && Math.Abs(value - minInclusive) > 1e-6 ? [minInclusive] : []);

    public static AppGen<bool> Bool(double trueProbability = 0.5)
        => new((rng, _) => rng.NextBool(trueProbability), value => value ? [false] : []);

    public static AppGen<T> OneOf<T>(params T[] choices)
        => new(
            (rng, _) => choices[rng.NextInt(0, choices.Length - 1)],
            value => Array.IndexOf(choices, value) > 0 ? [choices[0]] : []);

    public static AppGen<TEnum> EnumValue<TEnum>()
        where TEnum : struct, Enum
    {
        TEnum[] values = Enum.GetValues<TEnum>();
        return new((rng, _) => values[rng.NextInt(0, values.Length - 1)]);
    }

    public static AppGen<T[]> ArrayOf<T>(AppGen<T> elem, int minLength, int maxLength)
        => new(
            (rng, size) =>
            {
                int len = rng.NextInt(minLength, maxLength);
                T[] items = new T[len];
                for (int i = 0; i < len; i++)
                {
                    items[i] = elem.Sample(rng, size);
                }

                return items;
            },
            arr => arr.Length > minLength ? [arr[..Math.Max(minLength, arr.Length / 2)], arr[..(arr.Length - 1)]] : []);

    public static AppGen<(T1 A, T2 B)> Zip<T1, T2>(AppGen<T1> first, AppGen<T2> second)
        => new(
            (rng, size) => (first.Sample(rng, size), second.Sample(rng, size)),
            pair => first.Shrink(pair.A).Select(a => (a, pair.B)).Concat(second.Shrink(pair.B).Select(b => (pair.A, b))),
            pair => $"({first.Format(pair.A)}, {second.Format(pair.B)})");

    public static AppGen<(T1 A, T2 B, T3 C)> Zip<T1, T2, T3>(AppGen<T1> first, AppGen<T2> second, AppGen<T3> third)
        => new(
            (rng, size) => (first.Sample(rng, size), second.Sample(rng, size), third.Sample(rng, size)),
            t => first.Shrink(t.A).Select(a => (a, t.B, t.C))
                .Concat(second.Shrink(t.B).Select(b => (t.A, b, t.C)))
                .Concat(third.Shrink(t.C).Select(c => (t.A, t.B, c))),
            t => $"({first.Format(t.A)}, {second.Format(t.B)}, {third.Format(t.C)})");

    private static IEnumerable<int> ShrinkInt(int value, int minInclusive, int maxInclusive)
    {
        int target = minInclusive <= 0 && maxInclusive >= 0 ? 0 : minInclusive;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        int mid = (int)(target + (((long)value - target) / 2L));
        if (mid != value && mid != target && mid >= minInclusive && mid <= maxInclusive)
        {
            yield return mid;
        }
    }
}

internal static class AppPropertyTest
{
    public const int DefaultSeed = 0x57A0EFA2;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Property test runner catches any failure to shrink and report minimal counterexample.")]
    public static void ForAll<T>(
        AppGen<T> generator,
        Action<T> property,
        int trials = 120,
        int seed = DefaultSeed,
        int maxShrinkSteps = 100,
        string? label = null)
    {
        var rng = new AppDeterministicRng(seed);
        for (int trial = 0; trial < trials; trial++)
        {
            int size = Math.Min(100, 1 + ((trial * 100) / Math.Max(1, trials)));
            T sample = generator.Sample(rng, size);
            try
            {
                property(sample);
            }
            catch (Exception initialFailure)
            {
                (T minimal, Exception minimalFailure, int shrinks) = Shrink(sample, initialFailure, generator.Shrink, property, maxShrinkSteps);
                var sb = new StringBuilder();
                sb.Append(CultureInfo.InvariantCulture, $"Property{(string.IsNullOrEmpty(label) ? string.Empty : $" '{label}'")} falsified on trial {trial + 1}/{trials} (seed=0x{seed:X8}, shrinks={shrinks}).\n");
                sb.Append(CultureInfo.InvariantCulture, $"  Minimal witness : {generator.Format(minimal)}\n");
                sb.Append(CultureInfo.InvariantCulture, $"  Failure         : {minimalFailure.GetType().Name}: {minimalFailure.Message}");
                throw new XunitException(sb.ToString(), minimalFailure);
            }
        }
    }

    public static void ForAll<T1, T2>(
        AppGen<T1> first,
        AppGen<T2> second,
        Action<T1, T2> property,
        int trials = 120,
        int seed = DefaultSeed,
        string? label = null)
        => ForAll(AppGen.Zip(first, second), pair => property(pair.A, pair.B), trials, seed, label: label);

    public static void ForAll<T1, T2, T3>(
        AppGen<T1> first,
        AppGen<T2> second,
        AppGen<T3> third,
        Action<T1, T2, T3> property,
        int trials = 120,
        int seed = DefaultSeed,
        string? label = null)
        => ForAll(AppGen.Zip(first, second, third), t => property(t.A, t.B, t.C), trials, seed, label: label);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Shrinking tests smaller candidates until the failure ceases to reproduce.")]
    private static (T Minimal, Exception Failure, int Shrinks) Shrink<T>(
        T current,
        Exception currentFailure,
        Func<T, IEnumerable<T>> shrink,
        Action<T> property,
        int maxSteps)
    {
        int steps = 0;
        while (steps < maxSteps)
        {
            bool improved = false;
            foreach (T candidate in shrink(current))
            {
                try
                {
                    property(candidate);
                }
                catch (Exception candidateFailure)
                {
                    current = candidate;
                    currentFailure = candidateFailure;
                    steps++;
                    improved = true;
                    break;
                }
            }

            if (!improved)
            {
                break;
            }
        }

        return (current, currentFailure, steps);
    }
}

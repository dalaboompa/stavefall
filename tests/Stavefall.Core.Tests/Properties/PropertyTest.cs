using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Xunit.Sdk;

namespace Stavefall.Core.Tests.Properties;

/// <summary>
/// Deterministic, zero-dependency 64-bit Xoshiro256** / SplitMix64 PRNG used by property tests.
/// Guarantees bit-for-bit reproducibility across .NET versions and platforms.
/// </summary>
internal sealed class DeterministicRng
{
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;

    public DeterministicRng(ulong seed)
    {
        ulong z = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        _s0 = SplitMix64(ref z);
        _s1 = SplitMix64(ref z);
        _s2 = SplitMix64(ref z);
        _s3 = SplitMix64(ref z);
    }

    public DeterministicRng(int seed)
        : this(unchecked((ulong)(long)seed))
    {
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
        if (span == 0UL)
        {
            return unchecked((int)NextUInt64());
        }

        return unchecked((int)(minInclusive + (long)(NextUInt64() % span)));
    }

    public long NextLong(long minInclusive, long maxInclusive)
    {
        if (minInclusive >= maxInclusive)
        {
            return minInclusive;
        }

        ulong span = unchecked((ulong)(maxInclusive - minInclusive)) + 1UL;
        if (span == 0UL)
        {
            return unchecked((long)NextUInt64());
        }

        return unchecked(minInclusive + (long)(NextUInt64() % span));
    }

    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    public double NextDouble(double minInclusive, double maxInclusive)
        => minInclusive + ((maxInclusive - minInclusive) * NextDouble());

    public bool NextBool(double trueProbability = 0.5) => NextDouble() < trueProbability;

    public byte NextByte() => (byte)(NextUInt64() & 0xFFUL);

    public void NextBytes(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = NextByte();
        }
    }

    public T Choose<T>(ReadOnlySpan<T> items) => items[NextInt(0, items.Length - 1)];

    private static ulong SplitMix64(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong RotateLeft(ulong x, int k) => (x << k) | (x >> (64 - k));
}

/// <summary>Composable value generator with first-class shrinking support.</summary>
internal sealed class Gen<T>
{
    public Gen(Func<DeterministicRng, int, T> sample, Func<T, IEnumerable<T>>? shrink = null, Func<T, string>? format = null)
    {
        Sample = sample;
        Shrink = shrink ?? NoShrink;
        Format = format ?? DefaultFormat;
    }

    public Func<DeterministicRng, int, T> Sample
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

    public Gen<TResult> Select<TResult>(Func<T, TResult> map, Func<TResult, IEnumerable<TResult>>? shrink = null, Func<TResult, string>? format = null)
        => new((rng, size) => map(Sample(rng, size)), shrink, format);

    public Gen<T> Where(Func<T, bool> predicate, int maxAttempts = 64)
        => new(
            (rng, size) =>
            {
                for (int i = 0; i < maxAttempts; i++)
                {
                    T candidate = Sample(rng, size);
                    if (predicate(candidate))
                    {
                        return candidate;
                    }
                }

                throw new InvalidOperationException($"Gen<{typeof(T).Name}>.Where could not satisfy predicate after {maxAttempts} attempts.");
            },
            value => Shrink(value).Where(predicate),
            Format);

    private static IEnumerable<T> NoShrink(T _) => [];

    private static string DefaultFormat(T value)
        => value switch
        {
            null => "<null>",
            byte[] bytes => $"byte[{bytes.Length}] {{{string.Join(",", bytes.Take(16).Select(static b => $"0x{b:X2}"))}{(bytes.Length > 16 ? ",..." : string.Empty)}}}",
            string text => $"\"{text.Replace("\r", "\\r").Replace("\n", "\\n")}\" (len={text.Length})",
            Array arr => $"{arr.GetType().GetElementType()?.Name}[{arr.Length}]",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? value.ToString() ?? string.Empty
        };
}

/// <summary>Built-in primitive and collection generators with automatic minimal-witness shrinking.</summary>
internal static class Gen
{
    public const string AsciiAlphaNum = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 _-";

    public static Gen<int> Int(int minInclusive, int maxInclusive)
        => new(
            (rng, size) =>
            {
                int roll = rng.NextInt(0, 19);
                if (roll == 0)
                {
                    return minInclusive;
                }

                if (roll == 1)
                {
                    return maxInclusive;
                }

                if (roll == 2 && minInclusive <= 0 && maxInclusive >= 0)
                {
                    return 0;
                }

                return rng.NextInt(minInclusive, maxInclusive);
            },
            value => ShrinkInt(value, minInclusive, maxInclusive));

    public static Gen<long> Long(long minInclusive, long maxInclusive)
        => new(
            (rng, _) =>
            {
                int roll = rng.NextInt(0, 19);
                if (roll == 0)
                {
                    return minInclusive;
                }

                if (roll == 1)
                {
                    return maxInclusive;
                }

                if (roll == 2 && minInclusive <= 0 && maxInclusive >= 0)
                {
                    return 0L;
                }

                return rng.NextLong(minInclusive, maxInclusive);
            },
            value => ShrinkLong(value, minInclusive, maxInclusive));

    public static Gen<double> Double(double minInclusive, double maxInclusive, bool includeSpecials = false)
        => new(
            (rng, _) =>
            {
                if (includeSpecials)
                {
                    int special = rng.NextInt(0, 24);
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

                int edge = rng.NextInt(0, 19);
                if (edge == 0)
                {
                    return minInclusive;
                }

                if (edge == 1)
                {
                    return maxInclusive;
                }

                if (edge == 2 && minInclusive <= 0.0 && maxInclusive >= 0.0)
                {
                    return 0.0;
                }

                return rng.NextDouble(minInclusive, maxInclusive);
            },
            value => ShrinkDouble(value, minInclusive, maxInclusive));

    public static Gen<bool> Bool(double trueProbability = 0.5)
        => new((rng, _) => rng.NextBool(trueProbability), value => value ? [false] : []);

    public static Gen<T> OneOf<T>(params T[] choices)
        => new(
            (rng, _) => choices[rng.NextInt(0, choices.Length - 1)],
            value =>
            {
                int idx = Array.IndexOf(choices, value);
                return idx > 0 ? [choices[0]] : [];
            });

    public static Gen<TEnum> EnumValue<TEnum>(bool includeInvalid = false)
        where TEnum : struct, Enum
    {
        TEnum[] defined = Enum.GetValues<TEnum>();
        return new(
            (rng, _) =>
            {
                if (includeInvalid && rng.NextBool(0.25))
                {
                    int raw = rng.NextBool() ? rng.NextInt(-5, -1) : rng.NextInt(defined.Length + 1, defined.Length + 20);
                    return (TEnum)Enum.ToObject(typeof(TEnum), raw);
                }

                return defined[rng.NextInt(0, defined.Length - 1)];
            },
            value => defined.Length > 0 && !EqualityComparer<TEnum>.Default.Equals(value, defined[0]) ? [defined[0]] : []);
    }

    public static Gen<string> String(int minLength, int maxLength, string alphabet = AsciiAlphaNum)
        => new(
            (rng, size) =>
            {
                int cap = Math.Clamp(minLength + (int)Math.Round((maxLength - minLength) * (Math.Min(size, 100) / 100.0)), minLength, maxLength);
                int len = rng.NextInt(minLength, cap);
                if (len == 0)
                {
                    return string.Empty;
                }

                char[] chars = new char[len];
                for (int i = 0; i < len; i++)
                {
                    chars[i] = alphabet[rng.NextInt(0, alphabet.Length - 1)];
                }

                return new string(chars);
            },
            value => ShrinkString(value, minLength));

    public static Gen<byte[]> Bytes(int minLength, int maxLength)
        => new(
            (rng, size) =>
            {
                int cap = Math.Clamp(minLength + (int)Math.Round((maxLength - minLength) * (Math.Min(size, 100) / 100.0)), minLength, maxLength);
                int len = rng.NextInt(minLength, cap);
                byte[] buffer = new byte[len];
                rng.NextBytes(buffer);
                return buffer;
            },
            value => ShrinkArray(value, minLength, static b => b > 0 ? [(byte)0, (byte)(b / 2)] : []));

    public static Gen<T[]> ArrayOf<T>(Gen<T> elementGen, int minLength, int maxLength)
        => new(
            (rng, size) =>
            {
                int cap = Math.Clamp(minLength + (int)Math.Round((maxLength - minLength) * (Math.Min(size, 100) / 100.0)), minLength, maxLength);
                int len = rng.NextInt(minLength, cap);
                T[] items = new T[len];
                for (int i = 0; i < len; i++)
                {
                    items[i] = elementGen.Sample(rng, size);
                }

                return items;
            },
            value => ShrinkArray(value, minLength, elementGen.Shrink),
            arr => $"[{string.Join(", ", arr.Take(8).Select(elementGen.Format))}{(arr.Length > 8 ? $", ... (len={arr.Length})" : string.Empty)}]");

    public static Gen<(T1 A, T2 B)> Zip<T1, T2>(Gen<T1> first, Gen<T2> second)
        => new(
            (rng, size) => (first.Sample(rng, size), second.Sample(rng, size)),
            pair => ShrinkPair(pair, first.Shrink, second.Shrink),
            pair => $"({first.Format(pair.A)}, {second.Format(pair.B)})");

    public static Gen<(T1 A, T2 B, T3 C)> Zip<T1, T2, T3>(Gen<T1> first, Gen<T2> second, Gen<T3> third)
        => new(
            (rng, size) => (first.Sample(rng, size), second.Sample(rng, size), third.Sample(rng, size)),
            triple => ShrinkTriple(triple, first.Shrink, second.Shrink, third.Shrink),
            triple => $"({first.Format(triple.A)}, {second.Format(triple.B)}, {third.Format(triple.C)})");

    public static IEnumerable<int> ShrinkInt(int value, int minInclusive, int maxInclusive)
    {
        int target = minInclusive <= 0 && maxInclusive >= 0 ? 0 : minInclusive;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        int current = value;
        while (Math.Abs((long)current - target) > 1L)
        {
            int next = (int)(target + (((long)current - target) / 2L));
            if (next == current)
            {
                break;
            }

            if (next >= minInclusive && next <= maxInclusive)
            {
                yield return next;
            }

            current = next;
        }

        int step = value > target ? value - 1 : value + 1;
        if (step != target && step >= minInclusive && step <= maxInclusive)
        {
            yield return step;
        }
    }

    public static IEnumerable<long> ShrinkLong(long value, long minInclusive, long maxInclusive)
    {
        long target = minInclusive <= 0L && maxInclusive >= 0L ? 0L : minInclusive;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        long current = value;
        for (int i = 0; i < 32; i++)
        {
            long diff = current - target;
            if (diff is >= -1L and <= 1L)
            {
                break;
            }

            long next = target + (diff / 2L);
            if (next == current)
            {
                break;
            }

            if (next >= minInclusive && next <= maxInclusive)
            {
                yield return next;
            }

            current = next;
        }
    }

    public static IEnumerable<double> ShrinkDouble(double value, double minInclusive, double maxInclusive)
    {
        if (!double.IsFinite(value))
        {
            yield break;
        }

        double target = minInclusive <= 0.0 && maxInclusive >= 0.0 ? 0.0 : minInclusive;
        if (Math.Abs(value - target) < 1e-9)
        {
            yield break;
        }

        yield return target;
        double rounded = Math.Truncate(value);
        if (rounded >= minInclusive && rounded <= maxInclusive && Math.Abs(rounded - value) > 1e-9)
        {
            yield return rounded;
        }

        double half = target + ((value - target) * 0.5);
        if (half >= minInclusive && half <= maxInclusive && Math.Abs(half - value) > 1e-9)
        {
            yield return half;
        }
    }

    public static IEnumerable<string> ShrinkString(string value, int minLength)
    {
        if (value.Length <= minLength)
        {
            yield break;
        }

        if (minLength == 0)
        {
            yield return string.Empty;
        }

        int half = Math.Max(minLength, value.Length / 2);
        if (half < value.Length)
        {
            yield return value[..half];
            yield return value[(value.Length - half)..];
        }

        for (int i = 0; i < Math.Min(value.Length, 12); i++)
        {
            if (value.Length - 1 >= minLength)
            {
                yield return value.Remove(i, 1);
            }
        }
    }

    public static IEnumerable<T[]> ShrinkArray<T>(T[] array, int minLength, Func<T, IEnumerable<T>> shrinkElement)
    {
        if (array.Length > minLength)
        {
            if (minLength == 0)
            {
                yield return [];
            }

            int half = Math.Max(minLength, array.Length / 2);
            if (half < array.Length)
            {
                yield return array[..half];
                yield return array[(array.Length - half)..];
            }

            int maxRemovals = Math.Min(array.Length, 16);
            for (int i = 0; i < maxRemovals; i++)
            {
                if (array.Length - 1 < minLength)
                {
                    break;
                }

                T[] shorter = new T[array.Length - 1];
                if (i > 0)
                {
                    Array.Copy(array, 0, shorter, 0, i);
                }

                if (i < array.Length - 1)
                {
                    Array.Copy(array, i + 1, shorter, i, array.Length - i - 1);
                }

                yield return shorter;
            }
        }

        int maxElementShrinks = Math.Min(array.Length, 8);
        for (int i = 0; i < maxElementShrinks; i++)
        {
            foreach (T shrunk in shrinkElement(array[i]).Take(3))
            {
                T[] mutated = (T[])array.Clone();
                mutated[i] = shrunk;
                yield return mutated;
            }
        }
    }

    private static IEnumerable<(T1 A, T2 B)> ShrinkPair<T1, T2>(
        (T1 A, T2 B) pair,
        Func<T1, IEnumerable<T1>> shrinkFirst,
        Func<T2, IEnumerable<T2>> shrinkSecond)
    {
        foreach (T1 a in shrinkFirst(pair.A))
        {
            yield return (a, pair.B);
        }

        foreach (T2 b in shrinkSecond(pair.B))
        {
            yield return (pair.A, b);
        }
    }

    private static IEnumerable<(T1 A, T2 B, T3 C)> ShrinkTriple<T1, T2, T3>(
        (T1 A, T2 B, T3 C) triple,
        Func<T1, IEnumerable<T1>> shrinkFirst,
        Func<T2, IEnumerable<T2>> shrinkSecond,
        Func<T3, IEnumerable<T3>> shrinkThird)
    {
        foreach (T1 a in shrinkFirst(triple.A))
        {
            yield return (a, triple.B, triple.C);
        }

        foreach (T2 b in shrinkSecond(triple.B))
        {
            yield return (triple.A, b, triple.C);
        }

        foreach (T3 c in shrinkThird(triple.C))
        {
            yield return (triple.A, triple.B, c);
        }
    }
}

/// <summary>Deterministic property-test runner with greedy shrinking to minimal counterexamples.</summary>
internal static class PropertyTest
{
    public const int DefaultSeed = 0x57A0EFA1;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Property runner catches any assertion or runtime failure to shrink and report minimal counterexamples.")]
    public static void ForAll<T>(
        Gen<T> generator,
        Action<T> property,
        int trials = 150,
        int seed = DefaultSeed,
        int maxShrinkSteps = 150,
        string? label = null)
    {
        var rng = new DeterministicRng(seed);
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
                (T minimal, Exception minimalFailure, int shrinkSteps) = ShrinkToMinimal(
                    sample,
                    initialFailure,
                    generator.Shrink,
                    property,
                    maxShrinkSteps);

                var sb = new StringBuilder();
                sb.Append(CultureInfo.InvariantCulture, $"Property{(string.IsNullOrEmpty(label) ? string.Empty : $" '{label}'")} falsified on trial {trial + 1}/{trials} (seed=0x{seed:X8}, shrinks={shrinkSteps}).\n");
                sb.Append(CultureInfo.InvariantCulture, $"  Minimal witness : {generator.Format(minimal)}\n");
                if (shrinkSteps > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"  Original sample : {generator.Format(sample)}\n");
                }

                sb.Append(CultureInfo.InvariantCulture, $"  Failure         : {minimalFailure.GetType().Name}: {minimalFailure.Message}");
                throw new XunitException(sb.ToString(), minimalFailure);
            }
        }
    }

    public static void ForAll<T1, T2>(
        Gen<T1> first,
        Gen<T2> second,
        Action<T1, T2> property,
        int trials = 150,
        int seed = DefaultSeed,
        int maxShrinkSteps = 150,
        string? label = null)
        => ForAll(Gen.Zip(first, second), pair => property(pair.A, pair.B), trials, seed, maxShrinkSteps, label);

    public static void ForAll<T1, T2, T3>(
        Gen<T1> first,
        Gen<T2> second,
        Gen<T3> third,
        Action<T1, T2, T3> property,
        int trials = 150,
        int seed = DefaultSeed,
        int maxShrinkSteps = 150,
        string? label = null)
        => ForAll(Gen.Zip(first, second, third), triple => property(triple.A, triple.B, triple.C), trials, seed, maxShrinkSteps, label);

    public static void ForAllBool<T>(
        Gen<T> generator,
        Func<T, bool> predicate,
        int trials = 150,
        int seed = DefaultSeed,
        int maxShrinkSteps = 150,
        string? label = null)
        => ForAll(
            generator,
            value =>
            {
                if (!predicate(value))
                {
                    throw new XunitException($"Predicate returned false for {generator.Format(value)}");
                }
            },
            trials,
            seed,
            maxShrinkSteps,
            label);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Shrinking probes candidate inputs until the failure no longer reproduces.")]
    private static (T Minimal, Exception Failure, int ShrinkSteps) ShrinkToMinimal<T>(
        T current,
        Exception currentFailure,
        Func<T, IEnumerable<T>> shrink,
        Action<T> property,
        int maxShrinkSteps)
    {
        int steps = 0;
        while (steps < maxShrinkSteps)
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

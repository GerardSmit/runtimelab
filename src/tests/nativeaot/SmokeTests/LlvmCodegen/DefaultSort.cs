// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The compiler chooses how the default sort of arrays, spans and lists compares its elements: value types that
// implement "IComparable<T>" are compared directly if the code is not shared, all others with a delegate. Each case
// is checked against an insertion sort.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

internal static class Program
{
    private static readonly int[] s_lengths = { 0, 1, 2, 3, 16, 17, 1000 };

    private static bool s_success = true;

    private enum Color : short
    {
        Red = -5,
        Green = 0,
        Blue = 7,
        Yellow = 300,
    }

    private struct GenericComparable : IComparable<GenericComparable>
    {
        public int Value;

        public int CompareTo(GenericComparable other) => Value.CompareTo(other.Value);

        public override string ToString() => Value.ToString();
    }

    private struct NonGenericComparable : IComparable
    {
        public int Value;

        public int CompareTo(object other) => Value.CompareTo(((NonGenericComparable)other).Value);

        public override string ToString() => Value.ToString();
    }

    private struct NotComparable
    {
        public int Value;
    }

    private struct ThrowingComparable : IComparable<ThrowingComparable>
    {
        public int CompareTo(ThrowingComparable other) => throw new FormatException();
    }

    private sealed class ComparableClass : IComparable<ComparableClass>
    {
        public int Value;

        public int CompareTo(ComparableClass other) => other is null ? 1 : Value.CompareTo(other.Value);

        public override string ToString() => Value.ToString();
    }

    private sealed class InvertedComparer<T> : IComparer<T>
    {
        public int Compare(T x, T y) => Comparer<T>.Default.Compare(y, x);
    }

    private sealed class ThrowingComparer<T> : IComparer<T>
    {
        public int Compare(T x, T y) => throw new FormatException();
    }

    private static int Main()
    {
        Check("int", i => Pick(i, int.MinValue, int.MaxValue, -1, 0, 1, Random(i) % 100 - 50, Random(i)));
        Check("byte", i => (byte)Random(i));
        Check("sbyte", i => (sbyte)Random(i));
        Check("ulong", i => Pick<ulong>(i, 0, ulong.MaxValue, 1UL << 63, (ulong)Random(i) << 40, (ulong)Random(i)));
        Check("char", i => (char)Random(i));
        Check("float", i => Pick(i, float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.0f, 0.0f,
            float.MinValue, float.Epsilon, Random(i) % 100 - 50.5f));
        Check("double", i => Pick(i, double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, 0.0,
            double.MaxValue, -double.Epsilon, Random(i) % 100 - 50.5));
        Check("double NaN", i => double.NaN);
        Check("Half", i => Pick(i, Half.NaN, Half.PositiveInfinity, Half.NegativeInfinity, (Half)(-0.0f), (Half)0.0f,
            (Half)(Random(i) % 100 - 50)));
        Check("decimal", i => Pick(i, decimal.MinValue, decimal.MaxValue, 1.0m, 1.00m, (Random(i) % 100 - 50) / 4m));
        Check("DateTime", i => new DateTime(2000, 1, 1).AddHours(Random(i) % 100));
        Check("Guid", i => new Guid(Random(i) % 100, (short)Random(i + 1), 0, 0, 0, 0, 0, 0, 0, 0, 0));
        Check("enum", i => Pick(i, Color.Red, Color.Green, Color.Blue, Color.Yellow));
        Check("int?", i => Pick<int?>(i, null, int.MinValue, 0, Random(i) % 100));
        Check("IComparable<T> struct", i => new GenericComparable { Value = Random(i) % 100 - 50 });
        Check("IComparable struct", i => new NonGenericComparable { Value = Random(i) % 100 - 50 });
        Check("string", i => Pick(i, null, "", (Random(i) % 100).ToString()));
        Check("IComparable<T> class", i => Pick(i, null, new ComparableClass { Value = Random(i) % 100 }));
        Check("(string, int)", i => ((Random(i) % 10).ToString(), Random(i + 1) % 10));
        Check("(int, double)", i => (Random(i) % 10, Pick(i, double.NaN, -0.0, 0.0, Random(i + 1) % 10)));

        CheckNotComparable();
        CheckComparedDirectly();
        CheckThrows("throwing CompareTo", new ThrowingComparable[8], null);
        CheckThrows("throwing comparer of int", new int[8], new ThrowingComparer<int>());
        CheckThrows("throwing comparer of string", new string[8], new ThrowingComparer<string>());

        return s_success ? 100 : 1;
    }

    private static int Random(int i) => (int)(((uint)i * 2654435761u) >> 8);

    private static T Pick<T>(int i, params T[] values) => values[Random(i + 7919) % values.Length];

    private static void Fail(string name, string message)
    {
        Console.WriteLine($"FAILED: {name}: {message}");
        s_success = false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Check<T>(string name, Func<int, T> create)
    {
        foreach (int length in s_lengths)
        {
            T[] input = new T[length];
            for (int i = 0; i < length; i++)
            {
                input[i] = create(i);
            }

            string id = $"{name}[{length}]";
            T[] expected = InsertionSort(input, Comparer<T>.Default);
            T[] inverted = InsertionSort(input, new InvertedComparer<T>());

            T[] array = Copy(input);
            Array.Sort(array);
            Verify($"{id} Array.Sort", input, expected, array);

            array = Copy(input);
            array.AsSpan().Sort();
            Verify($"{id} Span.Sort", input, expected, array);

            List<T> list = new List<T>(input);
            list.Sort();
            Verify($"{id} List.Sort", input, expected, list.ToArray());

            array = Copy(input);
            Array.Sort(array, Comparer<T>.Default);
            Verify($"{id} Array.Sort with the default comparer", input, expected, array);

            array = Copy(input);
            Array.Sort(array, new InvertedComparer<T>());
            Verify($"{id} Array.Sort with an inverted comparer", input, inverted, array);

            array = Copy(input);
            Array.Sort(array, (x, y) => Comparer<T>.Default.Compare(y, x));
            Verify($"{id} Array.Sort with a comparison", input, inverted, array);

            T[] keys = Copy(input);
            int[] indices = new int[length];
            string[] texts = new string[length];
            for (int i = 0; i < length; i++)
            {
                indices[i] = i;
                texts[i] = i.ToString();
            }

            Array.Sort(keys, indices);
            Verify($"{id} Array.Sort with value type items", input, expected, keys);
            VerifyItems($"{id} value type items", input, keys, indices);

            keys = Copy(input);
            Array.Sort(keys, texts);
            Verify($"{id} Array.Sort with reference type items", input, expected, keys);
            VerifyItems($"{id} reference type items", input, keys, Array.ConvertAll(texts, int.Parse));

            keys = Copy(input);
            for (int i = 0; i < length; i++)
            {
                indices[i] = i;
            }
            Array.Sort(keys, indices, new InvertedComparer<T>());
            Verify($"{id} Array.Sort with items and an inverted comparer", input, inverted, keys);
            VerifyItems($"{id} items with an inverted comparer", input, keys, indices);

            for (int i = 0; i < 100; i++)
            {
                T value = (i < 50 && i < length) ? input[i] : create(i + 5000);
                VerifySearch($"{id} BinarySearch", expected, value, Array.BinarySearch(expected, value));
                VerifySearch($"{id} BinarySearch with the default comparer", expected, value,
                    Array.BinarySearch(expected, value, Comparer<T>.Default));
            }
        }
    }

    private static T[] Copy<T>(T[] array) => (T[])array.Clone();

    private static T[] InsertionSort<T>(T[] input, IComparer<T> comparer)
    {
        T[] array = Copy(input);
        for (int i = 1; i < array.Length; i++)
        {
            T value = array[i];
            int j = i - 1;
            while (j >= 0 && comparer.Compare(value, array[j]) < 0)
            {
                array[j + 1] = array[j];
                j--;
            }
            array[j + 1] = value;
        }
        return array;
    }

    // The sort is not stable, so elements that compare as equal can be in any order.
    private static void Verify<T>(string name, T[] input, T[] expected, T[] actual)
    {
        if (actual.Length != expected.Length)
        {
            Fail(name, "wrong length");
            return;
        }

        for (int i = 0; i < expected.Length; i++)
        {
            if (Comparer<T>.Default.Compare(expected[i], actual[i]) != 0)
            {
                Fail(name, $"element {i} is {actual[i]}, expected {expected[i]}");
                return;
            }
        }

        // The text tells apart values that compare as equal, such as negative and positive zero.
        string[] inputTexts = Array.ConvertAll(input, value => $"{value}");
        string[] actualTexts = Array.ConvertAll(actual, value => $"{value}");
        Array.Sort(inputTexts, StringComparer.Ordinal);
        Array.Sort(actualTexts, StringComparer.Ordinal);
        if (!inputTexts.AsSpan().SequenceEqual(actualTexts))
        {
            Fail(name, "the elements are not those of the input");
        }
    }

    private static void VerifyItems<T>(string name, T[] input, T[] keys, int[] items)
    {
        bool[] used = new bool[input.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            if (used[items[i]] || $"{input[items[i]]}" != $"{keys[i]}")
            {
                Fail(name, $"item {i} does not belong to its key");
                return;
            }
            used[items[i]] = true;
        }
    }

    private static void VerifySearch<T>(string name, T[] sorted, T value, int result)
    {
        Comparer<T> comparer = Comparer<T>.Default;
        bool correct;
        if (result >= 0)
        {
            correct = result < sorted.Length && comparer.Compare(sorted[result], value) == 0;
        }
        else
        {
            int next = ~result;
            correct = next <= sorted.Length
                && (next == 0 || comparer.Compare(sorted[next - 1], value) < 0)
                && (next == sorted.Length || comparer.Compare(sorted[next], value) > 0);
        }

        if (!correct)
        {
            Fail(name, $"wrong result {result} for {value}");
        }
    }

    private static void CheckNotComparable()
    {
        NotComparable[] array = new NotComparable[8];
        for (int i = 0; i < array.Length; i++)
        {
            array[i].Value = array.Length - i;
        }

        ExpectFailure<ArgumentException>("Array.Sort of a struct that is not comparable", () => Array.Sort(array));
        ExpectFailure<ArgumentException>("Array.BinarySearch of a struct that is not comparable",
            () => Array.BinarySearch(array, new NotComparable { Value = 3 }));
    }

    private static void CheckComparedDirectly()
    {
        string stackTrace = "";
        try
        {
            Array.Sort(new ThrowingComparable[8]);
        }
        catch (InvalidOperationException e)
        {
            stackTrace = e.InnerException.StackTrace;
        }

        if (!stackTrace.Contains("GenericArraySortHelper"))
        {
            Fail("IComparable<T> struct", $"compared with a delegate:\n{stackTrace}");
        }
    }

    private static void CheckThrows<T>(string name, T[] array, IComparer<T> comparer)
    {
        for (int i = 0; i < array.Length; i++)
        {
            if (typeof(T) == typeof(string))
            {
                array[i] = (T)(object)i.ToString();
            }
        }

        ExpectFailure<FormatException>($"Array.Sort with a {name}", () => Array.Sort(array, comparer));
        ExpectFailure<FormatException>($"Array.Sort of items with a {name}", () => Array.Sort(array, new int[array.Length], comparer));
        ExpectFailure<FormatException>($"Array.BinarySearch with a {name}", () => Array.BinarySearch(array, array[0], comparer));
    }

    private static void ExpectFailure<TInner>(string name, Action action) where TInner : Exception
    {
        try
        {
            action();
            Fail(name, "no exception");
        }
        catch (InvalidOperationException e)
        {
            if (e.InnerException is not TInner)
            {
                Fail(name, $"wrong inner exception {e.InnerException}");
            }
        }
    }
}

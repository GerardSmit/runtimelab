// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

// Tests "TrimUnusedJsonConverters": the reflection-based JSON resolver finds its built-in converters with typeof
// checks, and the compiler leaves out the code after a check for a type that cannot exist at run time. Most
// types below appear in this application in one form only (a property, an array element, a generic argument),
// so that a converter left out by mistake fails here.
internal static class Program
{
    private const int Pass = 100;
    private static int s_failures;

    private static int Main()
    {
        // The converter the resolver finds for a type that is reachable only through another type.
        CheckConverter(typeof(DateOnlyDto).GetProperty(nameof(DateOnlyDto.Date))!.PropertyType, "DateOnly");
        CheckConverter(typeof(DateOnlyDto).GetProperty(nameof(DateOnlyDto.Dates))!.PropertyType.GetElementType()!, "DateOnly");
        CheckConverter(typeof(DateOnlyDto).GetProperty(nameof(DateOnlyDto.DateList))!.PropertyType.GetGenericArguments()[0], "DateOnly");
        CheckConverter(typeof(Int128ArrayDto).GetProperty(nameof(Int128ArrayDto.Values))!.PropertyType.GetElementType()!, "Int128");
        CheckConverter(typeof(UInt128ListDto).GetProperty(nameof(UInt128ListDto.Values))!.PropertyType.GetGenericArguments()[0], "UInt128");
        CheckConverter(typeof(Box<Decimal64>).GetGenericArguments()[0], "Decimal64");
        CheckConverter(typeof(Box<>).MakeGenericType(typeof(Decimal32)).GetGenericArguments()[0], "Decimal32");

        // Round trips through the reflection-based serializer.
        Check(() => Roundtrip(new HalfDto { Value = (Half)1.5 }), """{"Value":1.5}""");
        Check(() => Roundtrip(new Box<BFloat16> { Value = (BFloat16)2 }), """{"Value":2}""");
        Check(() => Roundtrip(new DateTimeOffsetDto { Value = new DateTimeOffset(2024, 2, 29, 1, 2, 3, TimeSpan.Zero) }), """{"Value":"2024-02-29T01:02:03+00:00"}""");
        Check(() =>
        {
            Type boxType = typeof(Box<>).MakeGenericType(typeof(TimeOnly));
            object box = JsonSerializer.Deserialize("""{"Value":"12:34:56"}""", boxType)!;
            return JsonSerializer.Serialize(box, boxType);
        }, """{"Value":"12:34:56"}""");
        // Collections of value types are left out: their converters need code that NativeAOT cannot generate at
        // run time, with or without the typeof checks.

        // The same typeof checks in application code, on types that are reachable only through a generic
        // instantiation, an array or a name.
        Check(() => Classify(new List<OnlyAsGenericArgument>().GetType().GetGenericArguments()[0]), nameof(OnlyAsGenericArgument));
        Check(() => Classify(new OnlyAsArrayElement[1].GetType().GetElementType()!), nameof(OnlyAsArrayElement));
        Check(() => Classify(Type.GetType("OnlyByName")!), nameof(OnlyByName));
        Check(() => Classify(typeof(string)), "other");

        Console.WriteLine(s_failures == 0 ? "PASSED" : "FAILED");
        return s_failures == 0 ? Pass : 1;
    }

    private static string Roundtrip<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(T value)
    {
        string json = JsonSerializer.Serialize(value);
        return JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(json));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Classify(Type type)
    {
        if (type == typeof(OnlyAsGenericArgument)) return nameof(OnlyAsGenericArgument);
        if (type == typeof(OnlyAsArrayElement)) return nameof(OnlyAsArrayElement);
        if (type == typeof(OnlyByName)) return nameof(OnlyByName);
        return "other";
    }

    private static void CheckConverter(Type type, string expectedName)
    {
        // The built-in converter of a type is a JsonConverter<T> for exactly that type; without one the resolver
        // falls back to the converter for objects. The expected type is named rather than referenced, since a
        // typeof would keep its metadata.
        Check(() =>
        {
            JsonConverter converter = JsonSerializerOptions.Default.GetConverter(type);
            return converter.Type == type && converter.GetType().Namespace == "System.Text.Json.Serialization.Converters"
                ? type.Name
                : $"{converter.GetType()} for {converter.Type}";
        }, expectedName, $"converter for {expectedName}");
    }

    private static void Check(Func<string> test, string expected, [CallerArgumentExpression(nameof(test))] string? name = null)
    {
        string actual;
        try
        {
            actual = test();
        }
        catch (Exception e)
        {
            actual = $"{e.GetType()}: {e.Message}";
        }

        if (actual != expected)
        {
            Console.WriteLine($"FAIL: {name}: expected {expected}, got {actual}");
            s_failures++;
        }
    }
}

internal sealed class HalfDto { public Half Value { get; set; } }
internal sealed class DateTimeOffsetDto { public DateTimeOffset Value { get; set; } }
internal sealed class Int128ArrayDto { public Int128[] Values { get; set; } = []; }
internal sealed class UInt128ListDto { public List<UInt128> Values { get; set; } = []; }
internal sealed class Box<T> { public T Value { get; set; } = default!; }
internal sealed class DateOnlyDto
{
    public DateOnly Date { get; set; }
    public DateOnly[]? Dates { get; set; }
    public List<DateOnly>? DateList { get; set; }
}

internal sealed class OnlyAsGenericArgument { }
internal sealed class OnlyAsArrayElement { }
internal sealed class OnlyByName { }

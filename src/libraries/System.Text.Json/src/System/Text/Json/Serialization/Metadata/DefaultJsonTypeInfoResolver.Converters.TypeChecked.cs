// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TODO-LLVM: replaces the converter dictionary for trimming; remove once the compiler or the library can trim the converter dictionary. See issue #416.
// NAOT-LLVM: Looks up the built-in converters with a typeof check per type instead of a dictionary that holds an
// instance of each. ILC only keeps the code after "if (type == typeof(X))" when X's metadata is generated, which
// it is whenever a Type for X can exist at run time. A converter for a type the application never uses, with
// the generic code of JsonConverter<T>, JsonTypeInfo<T> and JsonPropertyInfo<T> it roots, is then left out.
// The lookup returns the same instances as the dictionary.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Numerics;

namespace System.Text.Json.Serialization.Metadata
{
    public partial class DefaultJsonTypeInfoResolver
    {
        private const string TypeCheckedConverterLookupSwitch = "System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver.IsTypeCheckedConverterLookupEnabled";

        [FeatureSwitchDefinition(TypeCheckedConverterLookupSwitch)]
        private static bool IsTypeCheckedConverterLookupEnabled { get; } =
            AppContext.TryGetSwitch(TypeCheckedConverterLookupSwitch, out bool isEnabled) && isEnabled;

        // Mirrors "s_defaultSimpleConverters != null": the fallback converters for property names are only
        // available once the reflection resolver has looked up a converter.
        private static bool s_typeCheckedSimpleConvertersUsed;

        [RequiresUnreferencedCode(JsonSerializer.SerializationUnreferencedCodeMessage)]
        [RequiresDynamicCode(JsonSerializer.SerializationRequiresDynamicCodeMessage)]
        private static JsonConverter GetTypeCheckedBuiltInConverter(Type typeToConvert)
        {
#if DEBUG
            if (!s_typeCheckedSimpleConvertersUsed)
            {
                // The checks must cover the same types, and return the same instances, as the dictionary.
                Dictionary<Type, JsonConverter> converters = GetDefaultSimpleConverters();
                foreach (KeyValuePair<Type, JsonConverter> entry in converters)
                {
                    Debug.Assert(GetTypeCheckedSimpleConverter(entry.Key) == entry.Value, $"No typeof check for {entry.Key}");
                }
            }
#endif
            s_typeCheckedSimpleConvertersUsed = true;

            JsonConverter? converter = GetTypeCheckedSimpleConverter(typeToConvert);
            if (converter is not null)
            {
                return converter;
            }

            s_defaultFactoryConverters ??= GetDefaultFactoryConverters();
            foreach (JsonConverterFactory factory in s_defaultFactoryConverters)
            {
                if (factory.CanConvert(typeToConvert))
                {
                    return factory;
                }
            }

            // Since the object and IEnumerable converters cover all types, we should have a converter.
            throw new UnreachableException();
        }

        private static bool TryGetTypeCheckedSimpleConverter(Type typeToConvert, [NotNullWhen(true)] out JsonConverter? converter)
        {
            converter = s_typeCheckedSimpleConvertersUsed ? GetTypeCheckedSimpleConverter(typeToConvert) : null;
            return converter is not null;
        }

        // The types of GetDefaultSimpleConverters. Each check must stay "if (typeToConvert == typeof(X)) return ...;",
        // which is the pattern ILC recognizes.
        private static JsonConverter? GetTypeCheckedSimpleConverter(Type typeToConvert)
        {
            if (typeToConvert == typeof(bool)) return JsonMetadataServices.BooleanConverter;
            if (typeToConvert == typeof(byte)) return JsonMetadataServices.ByteConverter;
            if (typeToConvert == typeof(byte[])) return JsonMetadataServices.ByteArrayConverter;
            if (typeToConvert == typeof(char)) return JsonMetadataServices.CharConverter;
            if (typeToConvert == typeof(DateTime)) return JsonMetadataServices.DateTimeConverter;
            if (typeToConvert == typeof(DateTimeOffset)) return JsonMetadataServices.DateTimeOffsetConverter;
            if (typeToConvert == typeof(DateOnly)) return JsonMetadataServices.DateOnlyConverter;
            if (typeToConvert == typeof(TimeOnly)) return JsonMetadataServices.TimeOnlyConverter;
            if (typeToConvert == typeof(Half)) return JsonMetadataServices.HalfConverter;
            if (typeToConvert == typeof(double)) return JsonMetadataServices.DoubleConverter;
            if (typeToConvert == typeof(decimal)) return JsonMetadataServices.DecimalConverter;
            if (typeToConvert == typeof(Guid)) return JsonMetadataServices.GuidConverter;
            if (typeToConvert == typeof(short)) return JsonMetadataServices.Int16Converter;
            if (typeToConvert == typeof(int)) return JsonMetadataServices.Int32Converter;
            if (typeToConvert == typeof(long)) return JsonMetadataServices.Int64Converter;
            if (typeToConvert == typeof(JsonElement)) return JsonMetadataServices.JsonElementConverter;
            if (typeToConvert == typeof(JsonDocument)) return JsonMetadataServices.JsonDocumentConverter;
            if (typeToConvert == typeof(Memory<byte>)) return JsonMetadataServices.MemoryByteConverter;
            if (typeToConvert == typeof(ReadOnlyMemory<byte>)) return JsonMetadataServices.ReadOnlyMemoryByteConverter;
            if (typeToConvert == typeof(object)) return JsonMetadataServices.ObjectConverter;
            if (typeToConvert == typeof(sbyte)) return JsonMetadataServices.SByteConverter;
            if (typeToConvert == typeof(float)) return JsonMetadataServices.SingleConverter;
            if (typeToConvert == typeof(string)) return JsonMetadataServices.StringConverter;
            if (typeToConvert == typeof(TimeSpan)) return JsonMetadataServices.TimeSpanConverter;
            if (typeToConvert == typeof(ushort)) return JsonMetadataServices.UInt16Converter;
            if (typeToConvert == typeof(uint)) return JsonMetadataServices.UInt32Converter;
            if (typeToConvert == typeof(ulong)) return JsonMetadataServices.UInt64Converter;
            if (typeToConvert == typeof(Int128)) return JsonMetadataServices.Int128Converter;
            if (typeToConvert == typeof(UInt128)) return JsonMetadataServices.UInt128Converter;
            if (typeToConvert == typeof(BFloat16)) return JsonMetadataServices.BFloat16Converter;
            if (typeToConvert == typeof(Decimal32)) return JsonMetadataServices.Decimal32Converter;
            if (typeToConvert == typeof(Decimal64)) return JsonMetadataServices.Decimal64Converter;
            if (typeToConvert == typeof(Decimal128)) return JsonMetadataServices.Decimal128Converter;
            if (typeToConvert == typeof(Uri)) return JsonMetadataServices.UriConverter;
            if (typeToConvert == typeof(Version)) return JsonMetadataServices.VersionConverter;
            return null;
        }
    }
}

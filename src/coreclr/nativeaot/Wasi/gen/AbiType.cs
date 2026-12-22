// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using ILCompiler.Wit;

#nullable enable

namespace ILCompiler.WitGenerator
{
    internal enum AbiKind
    {
        Bool,
        S8,
        U8,
        S16,
        U16,
        S32,
        U32,
        S64,
        U64,
        F32,
        F64,
        Char,
        String,
        List,
        Option,
        Result,
        Tuple,
        Record,
        Variant,
        Enum,
        Flags,
        Own,
        Borrow,
        Stream,
        Future,
        /// <summary>Types that the specification does not have as stable.</summary>
        Unsupported,
    }

    /// <summary>A type behind its aliases, with its layout in the canonical ABI of the component model.</summary>
    internal sealed class AbiType
    {
        public const int MaxFlatParameters = 16;
        public const int MaxFlatResults = 1;

        /// <summary>The number of parameters of an async import. Its results are always in memory.</summary>
        public const int MaxFlatAsyncParameters = 4;

        private AbiType(AbiKind kind, WitTypeDefinition? definition, AbiType?[] elements)
        {
            Kind = kind;
            Definition = definition;
            Elements = elements;
            switch (kind)
            {
                case AbiKind.Bool:
                case AbiKind.S8:
                case AbiKind.U8:
                    SetScalar(1, 'i');
                    break;
                case AbiKind.S16:
                case AbiKind.U16:
                    SetScalar(2, 'i');
                    break;
                case AbiKind.S32:
                case AbiKind.U32:
                case AbiKind.Char:
                case AbiKind.Own:
                case AbiKind.Borrow:
                case AbiKind.Stream:
                case AbiKind.Future:
                    SetScalar(4, 'i');
                    break;
                case AbiKind.S64:
                case AbiKind.U64:
                    SetScalar(8, 'l');
                    break;
                case AbiKind.F32:
                    SetScalar(4, 'f');
                    break;
                case AbiKind.F64:
                    SetScalar(8, 'd');
                    break;
                case AbiKind.String:
                case AbiKind.List:
                    Size = 8;
                    Alignment = 4;
                    Flat = "ii";
                    break;
                case AbiKind.Enum:
                    DiscriminantSize = GetDiscriminantSize(definition!.Members.Count);
                    SetScalar(DiscriminantSize, 'i');
                    break;
                case AbiKind.Flags:
                    SetScalar(definition!.Members.Count <= 8 ? 1 : definition.Members.Count <= 16 ? 2 : 4, 'i');
                    break;
                case AbiKind.Record:
                case AbiKind.Tuple:
                    Offsets = new int[elements.Length];
                    for (int i = 0; i < elements.Length; i++)
                    {
                        Offsets[i] = Align(Size, elements[i]!.Alignment);
                        Size = Offsets[i] + elements[i]!.Size;
                        Alignment = Math.Max(Alignment, elements[i]!.Alignment);
                        Flat += elements[i]!.Flat;
                    }
                    Size = Align(Size, Alignment);
                    break;
                case AbiKind.Option:
                case AbiKind.Result:
                case AbiKind.Variant:
                    DiscriminantSize = GetDiscriminantSize(elements.Length);
                    int caseAlignment = elements.Max(element => element?.Alignment ?? 1);
                    PayloadOffset = Align(DiscriminantSize, caseAlignment);
                    Alignment = Math.Max(DiscriminantSize, caseAlignment);
                    Size = Align(PayloadOffset + elements.Max(element => element?.Size ?? 0), Alignment);
                    string joined = "";
                    foreach (AbiType? element in elements)
                    {
                        joined = Join(joined, element?.Flat ?? "");
                    }
                    Flat = "i" + joined;
                    break;
            }
        }

        public AbiKind Kind { get; }

        /// <summary>The definition of a record, variant, enum, flags or resource.</summary>
        public WitTypeDefinition? Definition { get; }

        /// <summary>
        /// The fields of a record, the elements of a tuple, the element of a list, or the payloads of the cases, which are null
        /// for the ones without: an option has the cases none and some, a result ok and error. The element of a stream or future, which
        /// can be null.
        /// </summary>
        public AbiType?[] Elements { get; }

        public int Size { get; private set; }
        public int Alignment { get; private set; } = 1;

        /// <summary>The WebAssembly values: 'i' (i32), 'l' (i64), 'f' (f32) or 'd' (f64) for each.</summary>
        public string Flat { get; private set; } = "";
        public int DiscriminantSize { get; }
        public int PayloadOffset { get; }
        public int[] Offsets { get; } = Array.Empty<int>();

        /// <summary>Whether a list of it is copied as a whole.</summary>
        public bool IsNumber => Kind is >= AbiKind.S8 and <= AbiKind.F64;
        public bool HasCases => Kind is AbiKind.Option or AbiKind.Result or AbiKind.Variant;

        private void SetScalar(int size, char flat)
        {
            Size = size;
            Alignment = size;
            Flat = flat.ToString();
        }

        public static int Align(int offset, int alignment) => (offset + alignment - 1) / alignment * alignment;

        private static int GetDiscriminantSize(int cases) => cases <= 0x100 ? 1 : cases <= 0x10000 ? 2 : 4;

        private static string Join(string a, string b)
        {
            char[] result = (a.Length > b.Length ? a : b).ToCharArray();
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                result[i] = a[i] == b[i] ? a[i] : a[i] is 'i' or 'f' && b[i] is 'i' or 'f' ? 'i' : 'l';
            }
            return new string(result);
        }

        /// <summary>Whether the type, or one that it consists of, matches a condition.</summary>
        public bool Contains(Func<AbiType, bool> condition) =>
            condition(this) || Elements.Any(element => element is not null && element.Contains(condition));

        /// <summary>Whether it is, or contains, a stream or future.</summary>
        public bool HasChannels => Contains(type => type.Kind is AbiKind.Stream or AbiKind.Future);

        /// <summary>The streams and futures in the type, in the order in which the functions for them are numbered.</summary>
        public IEnumerable<AbiType> GetChannels()
        {
            foreach (AbiType? element in Elements)
            {
                if (element is not null)
                {
                    foreach (AbiType channel in element.GetChannels())
                    {
                        yield return channel;
                    }
                }
            }
            if (Kind is AbiKind.Stream or AbiKind.Future)
            {
                yield return this;
            }
        }

        public bool IsSupported => !Contains(type => type.Kind == AbiKind.Unsupported);

        public static AbiType Create(WitType type)
        {
            type = WitResolver.Unalias(type);
            AbiType?[] elements = Array.Empty<AbiType?>();
            WitTypeDefinition? definition = null;
            AbiKind kind;
            switch (type.Kind)
            {
                case <= WitTypeKind.String:
                    kind = (AbiKind)type.Kind;
                    break;
                case WitTypeKind.List:
                    kind = AbiKind.List;
                    elements = new AbiType?[] { Create(type.Arguments[0]!) };
                    break;
                case WitTypeKind.Stream:
                case WitTypeKind.Future:
                    kind = type.Kind == WitTypeKind.Stream ? AbiKind.Stream : AbiKind.Future;
                    elements = new[] { type.Arguments[0] is WitType argument ? Create(argument) : null };
                    break;
                case WitTypeKind.Option:
                    kind = AbiKind.Option;
                    elements = new[] { null, Create(type.Arguments[0]!) };
                    break;
                case WitTypeKind.Result:
                case WitTypeKind.Tuple:
                    kind = type.Kind == WitTypeKind.Result ? AbiKind.Result : AbiKind.Tuple;
                    elements = type.Arguments.Select(argument => argument is null ? null : Create(argument)).ToArray();
                    break;
                case WitTypeKind.Own:
                case WitTypeKind.Borrow:
                    kind = type.Kind == WitTypeKind.Own ? AbiKind.Own : AbiKind.Borrow;
                    definition = WitResolver.GetDefinition(type.Arguments[0]!);
                    break;
                case WitTypeKind.Named:
                    definition = type.Definition!;
                    kind = definition.Kind switch
                    {
                        WitDefinitionKind.Record => AbiKind.Record,
                        WitDefinitionKind.Variant => AbiKind.Variant,
                        WitDefinitionKind.Enum => AbiKind.Enum,
                        WitDefinitionKind.Flags => AbiKind.Flags,
                        _ => AbiKind.Own,
                    };
                    if (kind is AbiKind.Record or AbiKind.Variant)
                    {
                        elements = definition.Members.Select(member => member.Type is null ? null : Create(member.Type)).ToArray();
                    }
                    break;
                default:
                    kind = AbiKind.Unsupported;
                    break;
            }
            return new AbiType(kind, definition, elements);
        }

        public static AbiType CreateHandle(WitTypeDefinition resource, bool isOwned) =>
            new AbiType(isOwned ? AbiKind.Own : AbiKind.Borrow, resource, Array.Empty<AbiType?>());
    }
}

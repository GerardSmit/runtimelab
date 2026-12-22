// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace ILCompiler.Wit.Tests
{
    public class WitResolverTests
    {
        private static readonly string[] s_allFeatures = new[] { "clocks-timezone", "cli-exit-with-code", "network-error-code" };

        private static WitResolvedWorld Resolve(string text, string? world = null, params string[] features) =>
            WitResolver.Resolve("/app/world.wit", new[] { new WitSource("/app/world.wit", text) }, world, features);

        public static IEnumerable<object[]> WasiWorlds() => new[] { "0.2.8", "0.3.0" }.SelectMany(version =>
            GeneratorHost.ReadSources(GeneratorHost.GetDataPath("wasi/" + version + "/deps"))
                .Select(source => (source.Path, source.Text))
                .SelectMany(source => source.Text.Split('\n').Where(line => line.StartsWith("world ", StringComparison.Ordinal))
                    .Select(line => $"wasi:{Path.GetFileName(Path.GetDirectoryName(source.Path))}/{line.Split(' ')[1]}@{version}"))
                .Append("all")
                .Select(world => new object[] { version, world }));

        [Theory]
        [MemberData(nameof(WasiWorlds))]
        public void ReadsWasi(string version, string name)
        {
            string root = GeneratorHost.GetDataPath("wasi/" + version);
            foreach (string[] features in new[] { Array.Empty<string>(), s_allFeatures })
            {
                WitResolvedWorld world = WitResolver.Resolve(root, GeneratorHost.ReadSources(root), name, features);
                Assert.NotEmpty(world.Items);

                // What the linker gets is the same world, in one file.
                string text = WitWriter.Write(world);
                WitResolvedWorld copy = Resolve(text);
                Assert.Equal(text, WitWriter.Write(copy));
                Assert.Equal(world.ImportedInterfaces.Select(item => item.Id), copy.ImportedInterfaces.Select(item => item.Id));
                Assert.Equal(world.ExportedInterfaces.Select(item => item.Id), copy.ExportedInterfaces.Select(item => item.Id));
            }
        }

        [Fact]
        public void ReadsAllTypeItems()
        {
            WitResolvedWorld world = Resolve("""
                package a:b@1.2.3-rc.1+build.5;
                /* a /* nested */ comment */
                interface i {
                  type t = tuple<u8, list<string>, option<result<_, char>>, result<f32>, result<f64, s8>, result,>;
                  record %record { %type: t, func: bool }
                  flags f { a, b-c, D, }
                  resource r { constructor(a: u32); m: func(); s: static func() -> own<r>; %static: func(x: borrow<r>); }
                  type: func(type: t) -> r;
                }
                world w { import i; export f: func(); import n: interface { use i.{r as q}; g: async func(s: stream<u8>, f: future) -> q; } }
                """);
            Assert.Equal(new[] { "a:b/i@1.2.3-rc.1+build.5", "n" }, world.ImportedInterfaces.Select(item => item.Id));
            WitInterface item = world.ImportedInterfaces[0];
            Assert.Equal(new[] { "t", "record", "f", "r" }, item.Types.Select(type => type.Name));
            Assert.Equal(new[] { WitFunctionKind.Constructor, WitFunctionKind.Method, WitFunctionKind.Static, WitFunctionKind.Method }, item.Types[3].Functions.Select(function => function.Kind));
            Assert.Equal("type", Assert.Single(item.Functions).Name);
            Assert.True(world.ImportedInterfaces[1].Functions[0].IsAsync);
            string text = WitWriter.Write(world);
            Assert.Equal(text, WitWriter.Write(Resolve(text)));
        }

        [Fact]
        public void LeavesOutGatedItems()
        {
            const string Text = """
                package a:b@1.1.0;
                interface i {
                  @since(version = 1.0.0) a: func();
                  @since(version = 1.2.0) b: func();
                  @unstable(feature = c) c: func();
                  @since(version = 1.0.0) @deprecated(version = 1.1.0) d: func();
                }
                @unstable(feature = c) interface j {}
                world w { import i; @unstable(feature = c) import j; }
                """;
            Assert.Equal(new[] { "a", "d" }, Resolve(Text).ImportedInterfaces[0].Functions.Select(function => function.Name));
            Assert.Equal(new[] { "a", "c", "d" }, Resolve(Text, null, "c").ImportedInterfaces[0].Functions.Select(function => function.Name));
            Assert.Equal(2, Resolve(Text, null, "c").ImportedInterfaces.Count);
        }

        [Fact]
        public void IncludesWorlds()
        {
            WitResolvedWorld world = Resolve("""
                package a:b;
                interface i { type t = u8; }
                world first { import i; import f: func(); export g: func(); }
                world second { include first with { f as h } import i; import f: func(); }
                """, "second");
            Assert.Single(world.ImportedInterfaces);
            Assert.Equal(new[] { "f", "h" }, world.ImportedFunctions.Select(function => function.Name));
            Assert.Equal("g", Assert.Single(world.ExportedFunctions).Name);
        }

        // The linker does not accept the name of the package in it.
        [Fact]
        public void WritesNamesOfTheSamePackage()
        {
            string text = WitWriter.Write(Resolve("""
                package a:b@1.0.0;
                interface i { use c:d/j.{t}; }
                world w { import a:b/i@1.0.0; }
                package c:d { interface j { use k.{t}; } interface k { type t = u8; } }
                """));
            Assert.Contains("import %i;", text);
            Assert.Contains("use c:d/j.{%t};", text);
            Assert.Contains("use %k.{%t};", text);
        }

        [Fact]
        public void AddsTheInterfacesOfTypes()
        {
            WitResolvedWorld world = Resolve("""
                package a:b;
                interface types { resource r; }
                interface other { use types.{r}; }
                interface api { use types.{r}; use other.{r as s}; f: func(x: r) -> s; }
                world both { export types; export api; }
                world one { export api; }
                """, "both");
            Assert.Equal(new[] { "types", "api" }, world.ExportedInterfaces.Select(item => item.Name));
            Assert.Equal(new[] { "types", "other" }, world.ImportedInterfaces.Select(item => item.Name));
        }

        [Theory]
        [InlineData("interface i {}", 1, 1, "needs the name of its package")]
        [InlineData("package a:b;\nworld w { import x; }", 2, 18, "There is no interface 'x'")]
        [InlineData("package a:b;\nworld w { import c:d/x@1.0.0; }", 2, 18, "There is no package 'c:d@1.0.0'")]
        [InlineData("package a:b;\ninterface i { f: func(x: y); }\nworld w { import i; }", 2, 26, "There is no type 'y'")]
        [InlineData("package a:b;\ninterface i { type t = list<t>; }\nworld w { import i; }", 2, 20, "contains itself")]
        [InlineData("package a:b;\ninterface i { type t = u8; f: func(x: borrow<t>); }\nworld w { import i; }", 2, 46, "is not a resource")]
        [InlineData("package a:b;\ninterface i { record r { } }\nworld w { import i; }", 2, 22, "is empty")]
        [InlineData("package a:b;\ninterface i { f: func(); f: func(); }\nworld w { import i; }", 2, 26, "already has 'f'")]
        [InlineData("package a:b;\ninterface i { use j.{t}; }\ninterface j { use i.{t}; }\nworld w { import i; }", 2, 11, "through another interface")]
        [InlineData("package a:b;\nworld w { include w; }", 2, 7, "includes itself")]
        [InlineData("package a:b;\nworld w { import f func(); }", 2, 20, "Expected ';'")]
        [InlineData("package a:b;\nworld w { import Bad: func(); }", 2, 18, "is not a name")]
        [InlineData("package a:b@1.0;\nworld w { }", 1, 13, "Expected a version")]
        [InlineData("package a:b;\nworld w { } /* ", 2, 13, "has no end")]
        [InlineData("package a:b;\nworld v { }\nworld w { }", 1, 9, "'v', 'w'")]
        public void ReportsErrors(string text, int line, int column, string message)
        {
            WitSyntaxException exception = Assert.Throws<WitSyntaxException>(() => Resolve(text));
            Assert.Contains(message, exception.Message);
            Assert.Equal((line - 1, column - 1), exception.Span.Source.GetPosition(exception.Span.Start));
        }
    }
}

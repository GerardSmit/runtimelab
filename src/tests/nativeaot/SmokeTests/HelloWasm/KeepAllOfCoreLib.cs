// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection;

// The application keeps all of CoreLib, so the module imports every runtime function that CoreLib declares. The linker
// fails when one is missing, or when its declaration has another signature than the function (see Directory.Build.props).
int types = 0, methods = 0;
foreach (Type type in typeof(object).Assembly.GetTypes())
{
    types++;
    methods += type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Length;
}

object parsed = typeof(int).GetMethod("Parse", [typeof(string)]).Invoke(null, ["42"]);
Console.WriteLine($"{types} types, {methods} methods, parsed {parsed}");
return types > 1000 && methods > 10000 && (int)parsed == 42 ? 100 : 1;

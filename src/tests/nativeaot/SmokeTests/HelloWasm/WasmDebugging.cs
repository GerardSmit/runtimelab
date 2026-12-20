// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// This is a manual test. It is meant to be compiled and then stepped through with the debugger,
// verifiying the assertions provided in comments. Note as well that at this time, Debugger.Break
// does not work right (an upstream issue), so breakpoints have to be set manually.
//
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

unsafe partial class Program
{
    public static int Main()
    {
        SimpleStruct simpleStruct = new() { IntField = 1, FloatField = 2.0f };
        SimpleClass simpleClass = new() { IntField = 1, FloatField = 2.0f };

        TestBasicTypesDisplay(true, false, 'a', 1, -1, 2, -2, 3, -3, 4, -4, 5, -5, 1.0f, 2.0);
        TestEnumDisplay(DayOfWeek.Monday);
        TestByRefDisplay(ref simpleStruct, ref simpleClass);
        TestPointerDisplay(&simpleStruct);
        TestStringDisplay("Basic string");
        TestBasicArrayDisplay(new int[] { 1, 2, 3 }, new double[] { 1, 2, 3 });
        TestComplexArrayDisplay(new[] { simpleClass }, new[] { simpleStruct });
        TestBasicMultiDimensionalArrayDisplay(new int[,] { { 1, 2, 3 }, { 4, 5, 6 } });
        TestSimpleStructDisplay(simpleStruct);
        TestSimpleClassDisplay(simpleClass);
        TestDerivedClassDisplay(new() { IntField = 1, FloatField = 2.0f, LongField = 3 });
        TestRecursiveClassDisplay(new() { Value = 1, Next = new() { Value = 2 } });

        simpleStruct.TestStructInstanceMethod();
        simpleClass.TestClassInstanceMethod();
        TestVariables(5, simpleStruct, simpleClass);
        TestSourceFileResolved();
        TestMappedSourceFileResolved();
        TestInlinedCode(3);
        TestFunclets(4);
        TestFault(5);
        TestCallLines();
        TestStaticFields();
        TestMultipleDocuments(3);
        TestStepping(6); // Last, as the debugger steps in it: it cannot report breakpoints reliably afterwards.
        return 100;
    }

    // Not constants: the optimizer cannot fold the values of the inlined code below, so they stay in the debug info.
    private static int s_inlinedCodeZero;
    private static int s_inlinedCodeSink;

    private static void TestInlinedCode(int p1)
    {
        int result = InlinedCallee(p1 + s_inlinedCodeZero);
        Debugger.Break(); // "result" should be equal to "7".
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int InlinedCallee(int value)
    {
        int doubled = value * 2;
        Debugger.Break(); // In optimized code, the location should be in "InlinedCallee", inlined into "TestInlinedCode"; "doubled" should be "6".
        s_inlinedCodeSink = value + doubled; // The variables are still in use after the call.
        return doubled + 1;
    }

    private static void TestFunclets(int p1)
    {
        int frameLocal = p1;
        try
        {
            frameLocal++;
            ThrowIfNegative(-p1);
        }
        catch (InvalidOperationException) when (Filter(frameLocal))
        {
            frameLocal++;
        }
        finally
        {
            Debugger.Break(); // The location should be in "TestFunclets$Finally"; "frameLocal" should be equal to "6".
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowIfNegative(int value)
    {
        if (value < 0)
        {
            throw new InvalidOperationException();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Filter(int value) => value == 5;

    private static void TestStepping(int p1)
    {
        Debugger.Break(); // The debugger steps over the next two lines, into "SteppingCallee" and out of it.
        int a = p1 + 1;
        int b = SteppingCallee(a);
        Console.Write(b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SteppingCallee(int value)
    {
        int tripled = value * 3;
        return tripled;
    }

    private static void TestFault(int p1)
    {
        try
        {
            try
            {
                ThrowIfNegative(-p1);
            }
            finally
            {
                Debugger.Break(); // The location should be in "TestFault$Finally" ("$Fault" in optimized code, where the normal path has a copy of the finally).
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void TestCallLines()
    {
        // Each call is on a line of its own, within one statement.
        CallLinesHolder holder = new()
        {
            First = CallLinesCallee(1), // The caller of the first "Break" should be on this line.
            Second = CallLinesCallee(2), // The caller of the second "Break" should be on this line.
        };
        GC.KeepAlive(holder);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallLinesCallee(int value)
    {
        Debugger.Break(); // See "TestCallLines".
        return value;
    }

    private static void TestStaticFields()
    {
        StaticFieldsClass.IntStatic = 1;
        StaticFieldsClass.ObjectStatic = new SimpleClass() { IntField = 2 };
        StaticFieldsClass.ThreadStaticInt = 3;
        Debugger.Break(); // "IntStatic" should be "1", "ObjectStatic->IntField" - "2", "ThreadStaticInt" - "3".
    }

    private static void TestBasicTypesDisplay(
        bool boolTrue, bool boolFalse,
        char charA,
        byte i1, sbyte iM1, ushort i2, short iM2, uint i3, int iM3, ulong i4, long iM4, nuint i5, nint iM5,
        float f1, double d2)
    {
        Debugger.Break(); // All of the parameters should be inspectable and have their designated values.
    }

    private static void TestEnumDisplay(DayOfWeek dayOfWeek)
    {
        Debugger.Break(); // The "dayOfWeek" parameter should be inspectable and equal to "DayOfWeek.Monday".
    }

    private static void TestByRefDisplay(ref SimpleStruct p1, ref SimpleClass p2)
    {
        Debugger.Break(); // Both "p1" and "p2" parameters should be inspectable and equal to "{ 1, 2.0 }".
    }

    private static void TestPointerDisplay(SimpleStruct* p)
    {
        Debugger.Break(); // The "*p" value should be inspectable and equal to "{ 1, 2.0 }".
    }

    private static void TestStringDisplay(string s)
    {
        Debugger.Break(); // The "s" parameter should be inspectable and equal to "Basic string".
    }

    private static void TestBasicArrayDisplay(int[] p1, double[] p2)
    {
        Debugger.Break(); // Both "p1" and "p2" parameters should be inspectable and equal to "{ 1, 2, 3 }".
    }

    private static void TestComplexArrayDisplay(SimpleClass[] p1, SimpleStruct[] p2)
    {
        Debugger.Break(); // Both "p1" and "p2" parameters should be inspectable and equal to "{ { 1, 2.0 } }".
    }

    private static void TestBasicMultiDimensionalArrayDisplay(int[,] s)
    {
        Debugger.Break(); // The "s" parameter should be inspectable and equal to "{ { 1, 2, 3 }, { 4, 5, 6 }".
    }

    private static void TestSimpleStructDisplay(SimpleStruct s)
    {
        Debugger.Break(); // The "s" parameter should be inspectable and equal to "{ 1, 2.0 }".
    }

    private static void TestSimpleClassDisplay(SimpleClass s)
    {
        Debugger.Break(); // The "s" parameter should be inspectable and equal to "{ 1, 2.0 }".
    }

    private static void TestDerivedClassDisplay(DerivedClass s)
    {
        Debugger.Break(); // The "s" parameter should be inspectable and equal to "{ 1, 2.0, 3 }".
    }

    private static void TestRecursiveClassDisplay(RecursiveClass s)
    {
        Debugger.Break(); // The "s" parameter should be inspectable and equal to "{ 1, Next = { 2 } }".
    }

    private static void TestVariables(int p1, SimpleStruct p2, SimpleClass p3)
    {
        int unusedBasicLocal = 1;
        Debugger.Break(); // "unusedBasicLocal" should be equal to "1".

        SimpleClass unusedClassLocal = new() { IntField = 1, FloatField = 2.0f };
        Debugger.Break(); // "unusedClassLocal" should be equal to "{ 1, 2.0 }".

        int index;
        Debugger.Break(); // "index" should be to "0".
        for (index = 0; index < 10; index++) { }
        Debugger.Break(); // "index" should be to "10".

        SimpleClass classLocal = new() { IntField = 1 };
        Debugger.Break(); // "classLocal.IntField" should be equal to "1".
        classLocal.IntField = 2;
        Debugger.Break(); // "classLocal.IntField" should be equal to "2".

        SimpleStruct structLocal = new() { IntField = 1 };
        Debugger.Break(); // "structLocal.IntField" should be equal to "1".
        structLocal.IntField = 2;
        Debugger.Break(); // "structLocal.IntField" should be equal to "2".

        p2.IntField = p1;
        p3.IntField = p1;
        Debugger.Break(); // "p1", "p2.IntField" and "p3.IntField" should be equal to 5.

        structLocal = p2;
        Debugger.Break(); // "p2" and "structLocal" should be equal to "{ 5, 2.0 }".
        classLocal = p3;
        Debugger.Break(); // "p3" and "classLocal" should be equal to "{ 5, 2.0 }".
    }

    private static void TestSourceFileResolved()
    {
        Debugger.Break(); // This source code should be resolved and visible.
    }
}

struct SimpleStruct
{
    public int IntField;
    public float FloatField;

    public void TestStructInstanceMethod()
    {
        Debugger.Break(); // "this" should be equal to "{ 1, 2.0 }".
    }
}

class SimpleClass
{
    public int IntField;
    public float FloatField;

    public void TestClassInstanceMethod()
    {
        Debugger.Break(); // "this" should be equal to "{ 1, 2.0 }".
    }
}

class CallLinesHolder
{
    public int First;
    public int Second;
}

class DerivedClass : SimpleClass
{
    public long LongField;
}

class StaticFieldsClass
{
    public static int IntStatic;
    public static SimpleClass ObjectStatic;
    [ThreadStatic]
    public static int ThreadStaticInt;
}

class RecursiveClass
{
    public int Value;
    public RecursiveClass Next;
}

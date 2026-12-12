// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

class StackTraces
{
    internal static int Run()
    {
        TestStackTraceHidden.Run();
        TestLineNumbers.Run();
        TestLineNumbersAtJoins.Run();
        TestLineNumbersInHandlers.Run();

        return 100;
    }

    class TestStackTraceHidden
    {
        [DynamicDependency(nameof(HiddenMethodWithMetadata))]
        internal static void Run()
        {
            string s = null;
            StackTrace t = null;
            try
            {
                HiddenMethod(ref t);
            }
            catch (Exception ex)
            {
                s = ex.StackTrace;
            }

            Verify(s, false);
            Verify(t.ToString(), false);

            StringBuilder sb = new StringBuilder();
            foreach (StackFrame f in t.GetFrames())
                sb.AppendLine(f.ToString());

            Verify(sb.ToString(), true);

            if (GetSecretMethod(typeof(TestStackTraceHidden), nameof(HiddenMethodWithMetadata)) == null)
                throw new Exception();

            if (GetSecretMethod(typeof(TestStackTraceHidden), nameof(HiddenMethod)) != null)
                throw new Exception();

            static MethodInfo GetSecretMethod(Type t, string name) => t.GetMethod(name);

            static void Verify(string s, bool expected)
            {
                if (s.Contains(nameof(HiddenMethod)) != expected
                    || s.Contains(nameof(HiddenMethodWithMetadata)) != expected)
                    throw new Exception(s);
                if (!s.Contains(nameof(Collector)))
                    throw new Exception(s);
            }
        }

        [StackTraceHidden]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void HiddenMethod(ref StackTrace t) => HiddenMethodWithMetadata(ref t);

        [StackTraceHidden]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void HiddenMethodWithMetadata(ref StackTrace t) => Collector(ref t);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Collector(ref StackTrace t)
        {
            t = new StackTrace();
            throw new Exception();
        }
    }

    class TestLineNumbers
    {
        [MethodImpl(MethodImplOptions.NoOptimization)]
        static void MethodWithoutMetadata()
        {
#line 10 "MyFile1.cs"
            var sf1 = new StackFrame(needFileInfo: true);
            var sf2 = new StackFrame(needFileInfo: true);
#line 1 "MyFile2.cs"
            var sf3 = new StackFrame(needFileInfo: true);
#line default
            if (!sf1.GetFileName().EndsWith("MyFile1.cs", StringComparison.Ordinal) || sf1.GetFileLineNumber() != 10)
                throw new Exception(sf1.ToString());
            if (!sf2.GetFileName().EndsWith("MyFile1.cs", StringComparison.Ordinal) || sf2.GetFileLineNumber() != 11)
                throw new Exception(sf2.ToString());
            if (!sf3.GetFileName().EndsWith("MyFile2.cs", StringComparison.Ordinal) || sf3.GetFileLineNumber() != 1)
                throw new Exception(sf3.ToString());
        }

        [MethodImpl(MethodImplOptions.NoOptimization)]
        static void MethodWithMetadata()
        {
#line 10 "MyFile1.cs"
            var sf1 = new StackFrame(needFileInfo: true);
            var sf2 = new StackFrame(needFileInfo: true);
#line 1 "MyFile2.cs"
            var sf3 = new StackFrame(needFileInfo: true);
#line default
            if (!sf1.GetFileName().EndsWith("MyFile1.cs", StringComparison.Ordinal) || sf1.GetFileLineNumber() != 10)
                throw new Exception(sf1.ToString());
            if (!sf2.GetFileName().EndsWith("MyFile1.cs", StringComparison.Ordinal) || sf2.GetFileLineNumber() != 11)
                throw new Exception(sf2.ToString());
            if (!sf3.GetFileName().EndsWith("MyFile2.cs", StringComparison.Ordinal) || sf3.GetFileLineNumber() != 1)
                throw new Exception(sf3.ToString());
        }

        public static void Run()
        {
            typeof(TestLineNumbers).GetMethod(nameof(MethodWithMetadata), BindingFlags.Static | BindingFlags.NonPublic);

            MethodWithoutMetadata();
            if (GetMethodSecretly(typeof(TestLineNumbers), nameof(MethodWithoutMetadata)) != null)
                throw new Exception();

            GetMethodSecretly(typeof(TestLineNumbers), nameof(MethodWithMetadata)).Invoke(null, []);

            [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "That's the point")]
            static MethodInfo GetMethodSecretly(Type type, string name) => type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        }
    }

    class TestLineNumbersAtJoins
    {
        // The frame of a caller must report the line of the statement it is executing, also when that statement
        // continues in a block where several paths join (the arms of a conditional expression jump to the rest of
        // the statement). The calls on the line before store a different line, so a frame which keeps that one
        // reports the wrong line.

        [MethodImpl(MethodImplOptions.NoOptimization)]
        static void ConditionalJoinNoOpt(bool flag)
        {
#line 10 "Joins.cs"
            CheckCallerLine(10, 0);
            CheckCallerLine(11, flag ? 1 : 2);
#line default
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ConditionalJoin(bool flag, int value)
        {
#line 20 "Joins.cs"
            CheckCallerLine(20, value);
            CheckCallerLine(21, flag ? value * 3 : value + 7);
#line default
        }

        [MethodImpl(MethodImplOptions.NoOptimization)]
        static void IfElseJoinNoOpt(bool flag)
        {
            int value;
#line 30 "Joins.cs"
            CheckCallerLine(30, 0);
            if (flag)
            {
                value = 1;
            }
            else
            {
                value = 2;
            }
            CheckCallerLine(39, value);
#line default
        }

        [MethodImpl(MethodImplOptions.NoOptimization)]
        static void LoopJoinNoOpt(int count)
        {
            for (int i = 0; i < count; i++)
            {
#line 40 "Joins.cs"
                CheckCallerLine(40, i);
                CheckCallerLine(41, (i & 1) == 0 ? 1 : 2);
#line default
            }
#line 50 "Joins.cs"
            CheckCallerLine(50, count > 1 ? 1 : 2);
#line default
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void LoopJoin(int count)
        {
            for (int i = 0; i < count; i++)
            {
#line 60 "Joins.cs"
                CheckCallerLine(60, i);
                CheckCallerLine(61, (i & 1) == 0 ? i * 3 : i + 7);
#line default
            }
        }

        [MethodImpl(MethodImplOptions.NoOptimization)]
        static void ThrowAtJoinNoOpt(bool flag)
        {
            Exception exception = null;
            try
            {
#line 70 "Joins.cs"
                CheckCallerLine(70, 0);
                ThrowIfPositive(flag ? 1 : 2);
#line default
            }
            catch (Exception ex)
            {
                exception = ex;
            }

            StackFrame frame = new StackTrace(exception, fNeedFileInfo: true).GetFrame(1);
            if (frame.GetFileLineNumber() != 71 || !frame.GetFileName().EndsWith("Joins.cs", StringComparison.Ordinal))
                throw new Exception($"Expected line 71, got {frame}: {exception}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void CheckCallerLine(int expectedLine, int value)
        {
            StackFrame frame = new StackFrame(1, needFileInfo: true);
            if (frame.GetFileLineNumber() != expectedLine || !frame.GetFileName().EndsWith("Joins.cs", StringComparison.Ordinal))
                throw new Exception($"Expected line {expectedLine} for {value}, got {frame}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowIfPositive(int value)
        {
            if (value > 0)
                throw new Exception(value.ToString());
        }

        public static void Run()
        {
            foreach (bool flag in new[] { true, false })
            {
                ConditionalJoinNoOpt(flag);
                ConditionalJoin(flag, 5);
                IfElseJoinNoOpt(flag);
                ThrowAtJoinNoOpt(flag);
            }

            LoopJoinNoOpt(3);
            LoopJoin(3);
        }
    }

    class TestLineNumbersInHandlers
    {
        // Frames that are in a filter, catch or finally, frames of inlined code and frames that throw before their
        // first call must also report the right line.

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void InFilter(bool flag)
        {
            try
            {
                ThrowIfPositive(1);
            }
#line 10 "Handlers.cs"
            catch (Exception ex) when (CheckCallerLine(10, flag ? 1 : 2) && ex != null)
#line default
            {
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void InCatch(bool flag)
        {
            try
            {
                ThrowIfPositive(1);
            }
            catch (Exception)
            {
#line 20 "Handlers.cs"
                CheckCallerLine(20, 0);
                CheckCallerLine(21, flag ? 1 : 2);
#line default
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void InFinally(bool flag)
        {
            try
            {
                if (flag)
                    ThrowIfPositive(1);
            }
            finally
            {
#line 30 "Handlers.cs"
                CheckCallerLine(30, 0);
                CheckCallerLine(31, flag ? 1 : 2);
#line default
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void InlinedCallee(bool flag)
        {
#line 40 "Handlers.cs"
            CheckCallerLine(40, 0);
            InlinedChecks(flag ? 1 : 2);
#line default
        }

        // Inlined frames are not reported: the frame of the caller reports the line of the call to the inlinee.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void InlinedChecks(int value)
        {
            CheckCallerLine(41, value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int ThrowBeforeFirstCall(int[] array, int index)
        {
#line 50 "Handlers.cs"
            int value = array[index];
#line default
            CheckCallerLine(0, value);
            return value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool CheckCallerLine(int expectedLine, int value)
        {
            StackFrame frame = new StackFrame(1, needFileInfo: true);
            if (frame.GetFileLineNumber() != expectedLine || !frame.GetFileName().EndsWith("Handlers.cs", StringComparison.Ordinal))
                throw new Exception($"Expected line {expectedLine} for {value}, got {frame}");
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowIfPositive(int value)
        {
            if (value > 0)
                throw new Exception(value.ToString());
        }

        public static void Run()
        {
            foreach (bool flag in new[] { true, false })
            {
                InFilter(flag);
                InCatch(flag);
                try
                {
                    InFinally(flag);
                }
                catch (Exception) when (flag)
                {
                }
                InlinedCallee(flag);
            }

            Exception exception = null;
            try
            {
#line 60 "Handlers.cs"
                ThrowBeforeFirstCall(new int[1], 1);
#line default
            }
            catch (IndexOutOfRangeException ex)
            {
                exception = ex;
            }

            // The first frames can be those of the throw helper.
            StackFrame[] frames = new StackTrace(exception, fNeedFileInfo: true).GetFrames();
            int index = Array.FindIndex(frames, f => f.GetFileName()?.EndsWith("Handlers.cs", StringComparison.Ordinal) == true);
            if (index < 0 || frames[index].GetFileLineNumber() != 50)
                throw new Exception($"Expected line 50 of Handlers.cs: {exception}");

            // The call in the try region: the statement before it has no calls.
            StackFrame callerFrame = frames[index + 1];
            if (callerFrame.GetFileLineNumber() != 60 || !callerFrame.GetFileName().EndsWith("Handlers.cs", StringComparison.Ordinal))
                throw new Exception($"Expected line 60, got {callerFrame}: {exception}");
        }
    }
}

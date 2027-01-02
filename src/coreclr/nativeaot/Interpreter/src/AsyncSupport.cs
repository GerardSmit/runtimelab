// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NativeAot.Interpreter
{
    /// <summary>
    /// A call of "Start" or "AwaitUnsafeOnCompleted" of the builder of an async method.
    ///
    /// The state machine is a struct of the loaded assembly, so the app has no compiled code for these generic
    /// methods. This does their work: it runs the state machine, and puts it in a box when it has to wait.
    /// </summary>
    internal sealed unsafe class AsyncCall
    {
        private readonly string _name;
        private readonly InterpType _builder, _awaiter, _stateMachine;
        private InterpMethod _moveNext;
        private HostMethod _getTask;

        [ThreadStatic]
        private static Machine t_current;

        private AsyncCall(string name, InterpType builder, InterpType[] args)
        {
            _name = name;
            _builder = builder;
            _awaiter = args[0];
            _stateMachine = args[^1];
        }

        public int ArgumentCount => _name == "Start" ? 1 : 2;

        /// <summary>Returns null if this is another method.</summary>
        public static AsyncCall TryCreate(LoadedAssembly assembly, MethodSpecification method, GenericContext context)
        {
            if (method.Method.Kind != HandleKind.MemberReference)
                return null;
            MemberReference reference = assembly.Reader.GetMemberReference((MemberReferenceHandle)method.Method);
            string name = assembly.Reader.GetString(reference.Name);
            if (name is not ("Start" or "AwaitUnsafeOnCompleted" or "AwaitOnCompleted"))
                return null;
            InterpType builder = assembly.ResolveType(reference.Parent, context);
            if (builder.IsInterpreted || !builder.FullName.StartsWith("System.Runtime.CompilerServices.", StringComparison.Ordinal))
                return null;
            InterpType[] args = [.. method.DecodeSignature(assembly.Signatures, context)];
            return args[^1].IsInterpreted && args[^1].IsValueType ? new AsyncCall(name, builder, args) : null;
        }

        /// <summary>The arguments are the builder, the awaiter (not for "Start") and the state machine, all by reference.</summary>
        public void Invoke(byte* args, byte* limit)
        {
            if (_moveNext == null)
            {
                _stateMachine.Load();
                // An async void method has no task that anything can wait for.
                if (!_builder.FullName.Contains("AsyncVoid"))
                    _getTask = HostMethod.Get(_builder.Host.GetMethod("get_Task") ?? throw new MissingMethodException(_builder.FullName, "get_Task"), _builder);
                _moveNext = Array.Find(_stateMachine.Methods, m => m.Parameters.Length == 0 && (m.Name == "MoveNext" || m.Name.EndsWith(".MoveNext", StringComparison.Ordinal)));
            }
            if (_name == "Start")
                Start(args, limit);
            else
                Await(*(byte**)args, *(byte**)(args + 8), *(byte**)(args + 16));
        }

        private void Start(byte* args, byte* limit)
        {
            // What the method does to these does not leak to its caller.
            ExecutionContext context = ExecutionContext.Capture();
            SynchronizationContext synchronization = SynchronizationContext.Current;
            try
            {
                *(byte**)args = *(byte**)(args + 8);
                Interpreter.Run(_moveNext, args, limit);
            }
            finally
            {
                if (SynchronizationContext.Current != synchronization)
                    SynchronizationContext.SetSynchronizationContext(synchronization);
                if (context != null)
                    ExecutionContext.Restore(context);
            }
        }

        private void Await(byte* builder, byte* awaiter, byte* stateMachine)
        {
            Machine machine = t_current;
            if (machine == null || machine.Address != stateMachine)
            {
                // The first time, the state machine is still in the frame of the async method. The copy in the box and
                // the original have to use the same task, so make that first.
                if (_getTask != null)
                {
                    TaskResult result = default;
                    byte* slots = (byte*)Unsafe.AsPointer(ref result);
                    *(byte**)slots = builder;
                    Interpreter.CallHost(_getTask, slots, 0);
                }
                machine = new Machine { MoveNext = _moveNext, Box = Interpreter.Box(_stateMachine, stateMachine) };
            }
            object target = Interpreter.Box(_awaiter, awaiter);
            if (_name == "AwaitOnCompleted")
            {
                ((INotifyCompletion)target).OnCompleted(machine.Continue());
            }
            else
            {
                ((ICriticalNotifyCompletion)target).UnsafeOnCompleted(machine.Continue());
            }
        }

        [InlineArray(8)]
        private struct TaskResult { public object First; }

        private sealed class Machine
        {
            public InterpMethod MoveNext;
            public object Box;
            private ExecutionContext _context;
            private Action _continue;

            public byte* Address => (byte*)*(nint*)Unsafe.AsPointer(ref Box) + IntPtr.Size;

            public Action Continue()
            {
                _context = ExecutionContext.Capture();
                return _continue ??= () =>
                {
                    ExecutionContext context = _context;
                    if (context == null)
                        Run();
                    else
                        ExecutionContext.Run(context, static machine => ((Machine)machine).Run(), this);
                };
            }

            private void Run()
            {
                Machine previous = t_current;
                t_current = this;
                try
                {
                    Interpreter.Invoke(MoveNext, Box, null);
                }
                finally
                {
                    t_current = previous;
                }
            }
        }
    }
}

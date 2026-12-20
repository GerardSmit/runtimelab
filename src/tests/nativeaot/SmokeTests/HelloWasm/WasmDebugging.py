# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

import os
import sys
import traceback
import lldb

# When set (e.g. to "connect://localhost:1234"), the tests attach to a "wasmtime run -g <port>" gdbstub
# instead of launching wasmtime under LLDB (the latter does not work on Windows).
gdb_remote_url = os.environ.get('WASM_DEBUGGING_GDB_REMOTE')

# Set for the build with optimizations: methods are inlined there, and what is tied to unoptimized code (stepping) is not
# checked.
optimized_build = os.environ.get('WASM_DEBUGGING_OPTIMIZED') == '1'

# When set to "stepping", only the stepping test runs: it is the one that needs a launched program, while the others need the
# stub of the debugger of wasmtime (see "WasmDebuggingTestLauncher.sh").
only_test = os.environ.get('WASM_DEBUGGING_ONLY')

# This will be called by LLDB when the .py file is loaded.
def __lldb_init_module(debugger, internal_dict):
    # Workaround: default progress reporting mangles stdout output badly.
    debugger.HandleCommand('settings set show-progress false')
    if gdb_remote_url:
        debugger.SetAsync(False)
        debugger.HandleCommand(f'process connect --plugin wasm {gdb_remote_url}')
    else:
        # Workaround: https://github.com/llvm/llvm-project/issues/61899.
        debugger.HandleCommand('settings set target.disable-aslr false')
        debugger.HandleCommand('b Main')
        debugger.HandleCommand('r')
    try:
        run_wasm_debugging_tests(debugger)
    except BaseException:
        # An error in the script ends LLDB quietly, with the code of a success.
        traceback.print_exc(file=sys.stdout)
        print('==== WASM debugging tests crashed ====')
        exit_with_code(3)

def run_wasm_debugging_tests(debugger):
    print('==== Commencing WASM debugging testing ====')
    target = debugger.GetSelectedTarget()
    process = target.GetProcess()
    thread = process.GetSelectedThread();
    if not setup_wasm_debugging_tests(debugger, target, thread):
        print('==== WASM debugging tests setup failed ====')
        exit_with_code(2)

    if only_test == 'stepping':
        test_stepping(target, process, thread)
    elif optimized_build:
        # Optimized code does not keep the values of the parameters of the other tests, which are all inlined; what
        # these check is what optimized code adds: inlined frames, funclets that LLVM can inline, several documents.
        test_inlined_code(target, process, thread)
        test_funclets(target, process, thread)
        test_fault_funclet(target, process, thread)
        test_call_lines(target, process, thread)
        test_multiple_documents(target, process, thread)
    else:
        test_basic_types_display(target, process, thread)
        test_enum_display(target, process, thread)
        test_by_ref_display(target, process, thread)
        test_pointer_display(target, process, thread)
        test_string_display(target, process, thread)
        test_basic_array_display(target, process, thread)
        test_complex_array_display(target, process, thread)
        test_basic_multi_dimensional_array_display(target, process, thread)
        test_simple_struct_display(target, process, thread)
        test_simple_class_display(target, process, thread)
        test_derived_class_display(target, process, thread)
        test_recursive_class_display(target, process, thread)
        test_struct_instance_method(target, process, thread)
        test_class_instance_method(target, process, thread)
        test_variables(target, process, thread);
        test_source_file_resolved(target, process, thread)
        test_mapped_source_file_resolved(target, process, thread)
        test_inlined_code(target, process, thread)
        test_funclets(target, process, thread)
        test_fault_funclet(target, process, thread)
        test_call_lines(target, process, thread)
        test_static_fields(target, process, thread)
        test_multiple_documents(target, process, thread)
        test_stepping(target, process, thread)


    if all_tests_passed:
        print('==== All WASM debugging tests passed ====')
        exit_with_code(100)
    else:
        print('==== Some WASM debugging tests failed ====')
        exit_with_code(1)

def exit_with_code(code):
    # Of all the different methods to exit LLDB from python with a specific code this is the only one that works.
    # It is quite hacky though, as LLDB doesn't get a chance to clean anything up...
    sys.stdout.flush()
    os._exit(code)

def setup_wasm_debugging_tests(debugger, target, thread):
    # First, set up the Debugger.Break breakpoint.
    if not set_up_break_breakpoint(target):
        return False

    if gdb_remote_url:
        return True

    # Second, __vmctx->set() to enable expression evaluation.
    # Trailing '; 0' is a workaround for https://discourse.llvm.org/t/lldb-expressions-unknown-error-is-returned-upon-successful-evaluation/78012/2.
    main_frame = thread.GetSelectedFrame()
    assert main_frame.GetFunctionName() == 'WasmDebugging_Program__Main', main_frame.GetFunctionName()
    vmctxt_set_result = main_frame.EvaluateExpression('__vmctx->set(); 0').GetError()
    if not vmctxt_set_result.success:
        print(f'__vmctx->set() failed: {vmctxt_set_result}')
        return False

    return True

break_breakpoint_id = None

def set_up_break_breakpoint(target):
    global break_breakpoint_id
    if break_breakpoint_id is not None:
        if not gdb_remote_url:
            return True
        target.BreakpointDelete(break_breakpoint_id)

    dbp = target.BreakpointCreateByName('Break')
    if dbp.num_locations == 0:
        # Optimized code has no declaration of "Debugger.Break" to find it by; its symbol is there.
        target.BreakpointDelete(dbp.GetID())
        dbp = target.BreakpointCreateByRegex('Debugger__Break$')
    if dbp.num_locations == 0:
        print(f'Failed to set up {dbp}')
        return False
    dbp.SetOneShot(bool(gdb_remote_url))
    break_breakpoint_id = dbp.GetID()
    return True

def is_in_debugger_break(frame):
    return 'Debugger__Break' in (frame.GetFunctionName() or '')

def continue_process(target, process, anchor=None):
    # In optimized code (and when only one test runs) the tests that are not run still hit "Debugger.Break": "anchor" is the
    # method that the test starts in, and the process continues to its first stop.
    continue_process_once(target, process)
    if (optimized_build or only_test) and anchor is not None:
        thread = process.GetSelectedThread()
        for _ in range(200):
            if any(anchor in (thread.GetFrameAtIndex(i).GetFunctionName() or '') for i in range(thread.GetNumFrames())):
                return
            continue_process_once(target, process)

def continue_process_once(target, process):
    thread = process.GetSelectedThread()
    if gdb_remote_url and is_in_debugger_break(thread.GetFrameAtIndex(0)):
        # Workaround: with wasmtime's gdbstub, breakpoints stop being reported after a single step, and LLDB
        # single-steps to move off a breakpoint it continues from. So we use one-shot breakpoints, and get off the
        # "Debugger.Break" breakpoint address (where the next one goes) by running to the return address first.
        target.BreakpointCreateByAddress(thread.GetFrameAtIndex(1).GetPC()).SetOneShot(True)
        process.Continue()

    set_up_break_breakpoint(target)
    process.Continue()
    # Select the frame that called Debugger.Break.
    if is_in_debugger_break(thread.GetFrameAtIndex(0)):
        thread.SetSelectedFrame(1)

def test_basic_types_display(target, process, thread):
    test_values_display_single(
        target, process, thread, 'test_basic_types_display',
        [('boolTrue', 'true'), ('boolFalse', 'false'),
         ('charA', 'U+0061'),
         ('i1', '\'\\x01\''), ('iM1', '\'\\xff\''), # These render as C++ 'char's, which is not ideal
         ('i2', '2'), ('iM2', '-2'),
         ('i3', '3'), ('iM3', '-3'),
         ('i4', '4'), ('iM4', '-4'),
         ('i5', '5'), ('iM5', '-5'),
         ('f1', '1'), ('d2', '2')],
        use_get_variable_path=True)

def test_enum_display(target, process, thread):
    test_values_display_single(
        target, process, thread, 'test_enum_display',
        [('dayOfWeek', 'Monday')],
        use_get_variable_path=True)

def test_by_ref_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_byref_display',
        [('(*p1).IntField', '1'), ('(*p1).FloatField', '2'),
         ('(*p2)->IntField', '1'), ('(*p2)->FloatField', '2')])

def test_pointer_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_pointer_display',
        [('p->IntField', '1'), ('p->FloatField', '2')])

def test_string_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_string_display',
        [('&s->_firstChar', 'u"Basic string"')], # TODO-LLVM-DI: improve string display.
        use_get_summary=True)

def test_basic_array_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_basic_array_display',
        [('p1->Data[0]', '1'), ('p1->Data[1]', '2'), ('p1->Data[2]', '3'), ('p1->Length', '3'), # TODO-LLVM-DI: improve array indexing.
         ('p2->Data[0]', '1'), ('p2->Data[1]', '2'), ('p2->Data[2]', '3'), ('p2->Length', '3')]) # TODO-LLVM-DI: improve array display.

def test_complex_array_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_complex_array_display',
        [('p1->Data[0]->IntField', '1'), ('p1->Data[0]->FloatField', '2'),
         ('p2->Data[0].IntField', '1'), ('p2->Data[0].FloatField', '2')])

def test_basic_multi_dimensional_array_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_basic_multi_dimensional_array_display',
        [('s->Length', '6'),
         ('sizeof(s->LowerBounds) / sizeof(*s->LowerBounds)', '2'), ('s->LowerBounds[0]', '0'), ('s->LowerBounds[1]', '0'),
         ('sizeof(s->Lengths) / sizeof(*s->Lengths)', '2'), ('s->Lengths[0]', '2'), ('s->Lengths[1]', '3'),
         ('s->Data[0]', '1'), ('s->Data[1]', '2'), ('s->Data[2]', '3'),
         ('s->Data[3]', '4'), ('s->Data[4]', '5'), ('s->Data[5]', '6')])

def test_simple_struct_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_simple_struct_display',
        [('s.IntField', '1'), ('s.FloatField', '2')],
        use_get_variable_path=True)

def test_simple_class_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_simple_class_display',
        [('s->IntField', '1'), ('s->FloatField', '2')])

def test_derived_class_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_derived_class_display',
        [('s->IntField', '1'), ('s->FloatField', '2'), ('s->LongField', '3')])

def test_recursive_class_display(target, process, thread):
    test_values_display_single(target, process, thread, 'test_recursive_class_display',
        [('s->Value', '1'), ('s->Next->Value', '2')])

def test_struct_instance_method(target, process, thread):
    test_values_display_single(target, process, thread, 'test_struct_instance_method',
        [('__this->IntField', '1'), ('__this->FloatField', '2')])

def test_class_instance_method(target, process, thread):
    test_values_display_single(target, process, thread, 'test_class_instance_method',
        [('__this->IntField', '1'), ('__this->FloatField', '2')])

def test_variables(target, process, thread):
    test_values_display(target, process, thread, "test_variables",
        [[('unusedBasicLocal', '1')],
         [('unusedClassLocal->IntField', '1'), ('unusedClassLocal->FloatField', '2')],
         [('index', '0')],
         [('index', '10')],
         [('classLocal->IntField', '1')],
         [('classLocal->IntField', '2')],
         [('structLocal.IntField', '1')],
         [('structLocal.IntField', '2')],
         [('p1', '5'), ('p2.IntField', '5'), ('p3->IntField', '5')],
         [('p2.IntField', '5'), ('p2.FloatField', '2'), ('structLocal.IntField', '5'), ('structLocal.FloatField', '2')],
         [('p3->IntField', '5'), ('p3->FloatField', '2'), ('classLocal->IntField', '5'), ('classLocal->FloatField', '2')]])

def test_values_display_single(target, process, thread, pyname, expected_values, use_get_variable_path=False, use_get_summary=False):
    test_values_display(target, process, thread, pyname, [expected_values], use_get_variable_path, use_get_summary)

def test_values_display(target, process, thread, pyname, expected_states, use_get_variable_path=False, use_get_summary=False):
    start_test(pyname)
    for (state_index, expected_values) in enumerate(expected_states):
        continue_process(target, process)
        frame = thread.GetSelectedFrame()
        print(f'Inspecting: {frame}')
        for (name, value) in expected_values:
            if use_get_variable_path:
                actual_sb_value = frame.GetValueForVariablePath(name)
            else:
                actual_sb_value = frame.EvaluateExpression(name)
                if gdb_remote_url and not actual_sb_value.GetError().Success():
                    # Expression evaluation does not work over the gdbstub; variable paths cover most cases, but
                    # they name "this" as is and do not accept "->" on references.
                    path = name.replace('__this', 'this')
                    actual_sb_value = frame.GetValueForVariablePath(path)
                    if actual_sb_value.GetValue() is None:
                        actual_sb_value = frame.GetValueForVariablePath(path.replace('->', '.'))
            if use_get_summary:
                actual_value_as_string = actual_sb_value.GetSummary()
            else:
                actual_value_as_string = actual_sb_value.GetValue()
            if actual_value_as_string != value:
                fail_test(f'unexpected "{name}": "{actual_value_as_string}" (expected "{value}")')
                # Still go through the remaining stops so that the following tests start at the right one.
                for _ in expected_states[state_index + 1:]:
                    continue_process(target, process)
                return
    pass_test()

def test_source_file_resolved(target, process, thread):
    start_test('test_source_file_resolved')
    continue_process(target, process)
    source_file = thread.GetSelectedFrame().line_entry.file;
    print(f'File under test: "{source_file}"')
    end_test(source_file.exists, f'"{source_file}" not found')

def test_mapped_source_file_resolved(target, process, thread):
    start_test('test_mapped_source_file_resolved')
    path = os.path.abspath(os.path.dirname(__file__))
    path = os.path.join(path, "WasmDebuggingMappedPath")
    print(f'Mapping MAPPED_PATH to "{path}"')
    target.GetDebugger().HandleCommand(f'settings set target.source-map MAPPED_PATH "{path}"')
    continue_process(target, process)

    source_file = thread.GetSelectedFrame().line_entry.file;
    print(f'File under test: "{source_file}"')
    end_test(source_file.exists, f'"{source_file}" not found')

def test_inlined_code(target, process, thread):
    start_test('test_inlined_code')
    continue_process(target, process, 'TestInlinedCode')
    # The callee is only inlined in optimized code; in both cases it should be the selected frame, followed by its caller.
    callee_frame = thread.GetFrameAtIndex(1)
    # The optimizer folds the parameter into the value of the local, which is all that is left of them.
    if not check_frame(callee_frame, 'InlinedCallee', source_line('"doubled" should be "6"'),
                       [('doubled', '6')] if optimized_build else [('value', '3'), ('doubled', '6')]):
        return
    if optimized_build and not callee_frame.IsInlined():
        fail_test('"InlinedCallee" is not an inlined frame')
        return
    if not check_frame(thread.GetFrameAtIndex(2), 'TestInlinedCode', source_line('InlinedCallee(p1 + '), []):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestInlinedCode', source_line('"result" should be equal to "7"'),
                       [] if optimized_build else [('result', '7')]):
        return
    pass_test()

def test_funclets(target, process, thread):
    start_test('test_funclets')
    # There is no "Debugger.Break" in the filter, stop at its line instead.
    filter_line = source_line('when (Filter(frameLocal))')
    filter_bp = target.BreakpointCreateByLocation('WasmDebugging.cs', filter_line)
    filter_bp.SetOneShot(True)
    continue_process(target, process, 'TestFunclets')
    # In optimized code "p1" is dead in the funclets: it has no home on the shadow frame the funclets see, and is listed as
    # optimized out. The finally of an optimized method is cloned for the normal path, which leaves a "fault" funclet.
    filter_variables = [('frameLocal', '5')] if optimized_build else [('p1', '4'), ('frameLocal', '5')]
    unavailable_variables = ['p1'] if optimized_build else []
    if not check_frame(thread.GetSelectedFrame(), 'Filter', filter_line, filter_variables, unavailable_variables):
        return

    # The exception is caught inside of the try of the finally, so there is no exceptional path through it: the
    # finally of optimized code runs in the method itself, from the copy that the normal path has.
    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestFunclets' if optimized_build else 'Finally',
                       source_line('"TestFunclets$Finally"'), [('p1', '4')] if optimized_build else [('p1', '4'), ('frameLocal', '6')]):
        return
    pass_test()

def test_fault_funclet(target, process, thread):
    start_test('test_fault_funclet')
    # An exception that leaves the try runs the finally from the unwind code of the method. Optimized code has a copy of
    # the finally for the normal path, which leaves the handler of the exceptional path to be a "fault".
    continue_process(target, process, 'TestFault')
    handler_frame = thread.GetFrameAtIndex(1)
    handler_name = handler_frame.GetFunctionName() or ''
    kind = 'Fault' if optimized_build else 'Finally'
    # LLVM can inline the funclet, in which case its frame is the one of the method (and of "kind", if it shows its own).
    if ('TestFault' not in handler_name) or (not optimized_build and kind not in handler_name):
        fail_test(f'"{handler_name}" is not the handler of "TestFault"')
        return
    if not check_frame(handler_frame, 'TestFault', source_line('"TestFault$Finally"'), []):
        return

    # The code that calls the funclet has the line of the handler, not line zero ("not user code"), up to the caller.
    for index in range(2, thread.GetNumFrames()):
        frame = thread.GetFrameAtIndex(index)
        name = frame.GetFunctionName() or ''
        print(f'Inspecting: {frame}')
        if frame.line_entry.line == 0:
            fail_test(f'unexpected line zero in "{name}"')
            return
        if 'Program__Main' in name:
            break
    pass_test()

def test_stepping(target, process, thread):
    start_test('test_stepping')
    continue_process(target, process, 'TestStepping')
    if optimized_build or gdb_remote_url:
        # Stepping follows the lines of unoptimized code, and needs LLDB to launch the program: the stub of the debugger
        # of wasmtime does not step the way LLDB asks it to.
        print('Skipped')
        pass_test()
        return

    first_line = source_line('The debugger steps over')
    debugger = target.GetDebugger()
    debugger.SetAsync(False)
    # The stop is in "Debugger.Break", which has no line information: get back to the caller first.
    thread.StepOut()
    for line in [first_line + 1, first_line + 2]:
        thread.StepOver()
        if not check_frame(thread.GetFrameAtIndex(0), 'TestStepping', line, []):
            return

    thread.StepInto()
    if not check_frame(thread.GetFrameAtIndex(0), 'SteppingCallee', source_line('int tripled = value * 3;'), [('value', '7')]):
        return
    thread.StepOver()
    if not check_frame(thread.GetFrameAtIndex(0), 'SteppingCallee', source_line('return tripled;'), [('tripled', '21')]):
        return
    thread.StepOut()
    if not check_frame(thread.GetFrameAtIndex(0), 'TestStepping', first_line + 2, []):
        return
    pass_test()

def test_call_lines(target, process, thread):
    start_test('test_call_lines')
    # The line of a call is the one of the call instruction. C# has one sequence point for the statement, so these are
    # within the multi-line statement (the compiler gives each call its own line when its IL has sequence points between).
    first_line = source_line('CallLinesHolder holder = new()')
    last_line = source_line('GC.KeepAlive(holder)')
    continue_process(target, process, 'TestCallLines')
    if not check_frame(thread.GetFrameAtIndex(1), 'CallLinesCallee', source_line('See "TestCallLines"'), [('value', '1')]):
        return
    caller = thread.GetFrameAtIndex(2)
    if 'TestCallLines' not in (caller.GetFunctionName() or '') or not first_line <= caller.line_entry.line < last_line:
        fail_test(f'unexpected caller: "{caller.GetFunctionName()}" at line {caller.line_entry.line} (expected the statement at lines {first_line}-{last_line - 1})')
        return

    continue_process(target, process)
    caller = thread.GetFrameAtIndex(2)
    if 'TestCallLines' not in (caller.GetFunctionName() or '') or not first_line <= caller.line_entry.line < last_line:
        fail_test(f'unexpected caller: "{caller.GetFunctionName()}" at line {caller.line_entry.line} (expected the statement at lines {first_line}-{last_line - 1})')
        return
    pass_test()

def test_static_fields(target, process, thread):
    start_test('test_static_fields')
    continue_process(target, process)
    print(f'Inspecting: {thread.GetSelectedFrame()}')
    int_static = target.FindFirstGlobalVariable('StaticFieldsClass::IntStatic')
    if int_static.GetValue() != '1':
        fail_test(f'unexpected "IntStatic": "{int_static.GetValue()}" (expected "1")')
        return
    object_static_field = target.FindFirstGlobalVariable('StaticFieldsClass::ObjectStatic').Dereference().GetChildMemberWithName('IntField')
    if object_static_field.GetValue() != '2':
        fail_test(f'unexpected "ObjectStatic->IntField": "{object_static_field.GetValue()}" (expected "2")')
        return
    # Thread statics are only declared, as their storage is found at runtime (TODO-LLVM-DI: support them).
    static_fields_type = target.FindFirstType('WasmDebugging_StaticFieldsClass')
    if not static_fields_type.GetStaticFieldWithName('ThreadStaticInt').IsValid():
        fail_test(f'"ThreadStaticInt" is not declared in "{static_fields_type}"')
        return
    pass_test()

def test_multiple_documents(target, process, thread):
    start_test('test_multiple_documents')
    # Code with "#line" directives is attributed to the document they name, including code inlined from another method.
    continue_process(target, process, 'TestMultipleDocuments')
    # The values are constants, which optimized code folds.
    if not check_frame(thread.GetFrameAtIndex(1), 'DocumentsCallee', 2001, [] if optimized_build else [('value', '3'), ('tripled', '9')]):
        return
    if not check_file(thread.GetFrameAtIndex(1), 'WasmDebuggingRedirected.cs'):
        return
    if not check_frame(thread.GetFrameAtIndex(2), 'TestMultipleDocuments', 15, []):
        return
    if not check_file(thread.GetFrameAtIndex(2), 'WasmDebuggingDocuments.cs'):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestMultipleDocuments', 16, [] if optimized_build else [('result', '10')]):
        return
    if not check_file(thread.GetSelectedFrame(), 'WasmDebuggingDocuments.cs'):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestMultipleDocuments', 3001, [] if optimized_build else [('result', '11')]):
        return
    if not check_file(thread.GetSelectedFrame(), 'WasmDebuggingRedirected.cs'):
        return
    pass_test()

def source_line(text):
    # The line of the test source that contains "text"; the tests do not depend on the position of the lines.
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'WasmDebugging.cs')
    with open(path, encoding='utf-8') as source:
        for number, line in enumerate(source, 1):
            if text in line:
                return number
    raise Exception(f'"{text}" is not in "{path}"')

def check_file(frame, file_name):
    actual_file_name = frame.line_entry.file.basename
    if actual_file_name != file_name:
        fail_test(f'unexpected file: "{actual_file_name}" (expected "{file_name}")')
        return False
    return True

def check_frame(frame, function_name, line, expected_values, unavailable_values=()):
    print(f'Inspecting: {frame}')
    # The function name is one name or the names to choose from.
    names = function_name if isinstance(function_name, tuple) else (function_name,)
    actual_function_name = frame.GetFunctionName() or ''
    if not any(name in actual_function_name for name in names) or frame.line_entry.line != line:
        fail_test(f'unexpected location: "{frame.GetFunctionName()}" at line {frame.line_entry.line} (expected "{function_name}" at line {line})')
        return False
    visible_variables = [variable.GetName() for variable in frame.GetVariables(True, True, False, True)]
    for (name, value) in expected_values:
        actual_value_as_string = frame.GetValueForVariablePath(name).GetValue()
        if actual_value_as_string != value:
            fail_test(f'unexpected "{name}": "{actual_value_as_string}" (expected "{value}"); the frame has {visible_variables}')
            return False
    for name in unavailable_values:
        # Described, without a value.
        if (name not in visible_variables) or (frame.GetValueForVariablePath(name).GetValue() is not None):
            fail_test(f'"{name}" should be listed as optimized out; the frame has {visible_variables}')
            return False
    return True

all_tests_passed = True
current_test_name = None

def start_test(name):
    global current_test_name
    current_test_name = name
    print(f'== [{name}] started')
    sys.stdout.flush()

def end_test(success, details):
    global current_test_name
    assert current_test_name is not None
    if success:
        print(f'== [{current_test_name}] passed')
    else:
        print(f'== [{current_test_name}] failed ({details})')
        global all_tests_passed
        all_tests_passed = False
    current_test_name = None

def pass_test():
    end_test(True, None)

def fail_test(details):
    end_test(False, details)

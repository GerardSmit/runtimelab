# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

import os
import sys
import lldb

# When set (e.g. to "connect://localhost:1234"), the tests attach to a "wasmtime run -g <port>" gdbstub
# instead of launching wasmtime under LLDB (the latter does not work on Windows).
gdb_remote_url = os.environ.get('WASM_DEBUGGING_GDB_REMOTE')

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
    run_wasm_debugging_tests(debugger)

def run_wasm_debugging_tests(debugger):
    print('==== Commencing WASM debugging testing ====')
    target = debugger.GetSelectedTarget()
    process = target.GetProcess()
    thread = process.GetSelectedThread();
    if not setup_wasm_debugging_tests(debugger, target, thread):
        print('==== WASM debugging tests setup failed ====')
        exit_with_code(2)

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
    test_static_fields(target, process, thread)
    test_multiple_documents(target, process, thread)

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
        print(f'Failed to set up {dbp}')
        return False
    dbp.SetOneShot(bool(gdb_remote_url))
    break_breakpoint_id = dbp.GetID()
    return True

def is_in_debugger_break(frame):
    return 'Debugger__Break' in (frame.GetFunctionName() or '')

def continue_process(target, process):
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
    continue_process(target, process)
    # The callee is only inlined in optimized code; in both cases it should be the selected frame, followed by its caller.
    if not check_frame(thread.GetFrameAtIndex(1), 'InlinedCallee', 55, [('value', '3')]):
        return
    if not check_frame(thread.GetFrameAtIndex(2), 'TestInlinedCode', 47, []):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestInlinedCode', 48, [('result', '7')]):
        return
    pass_test()

def test_funclets(target, process, thread):
    start_test('test_funclets')
    # There is no "Debugger.Break" in the filter, stop at its line instead.
    filter_bp = target.BreakpointCreateByLocation('WasmDebugging.cs', 67)
    filter_bp.SetOneShot(True)
    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'Filter', 67, [('p1', '4'), ('frameLocal', '5')]):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'Finally', 73, [('p1', '4'), ('frameLocal', '6')]):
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
    continue_process(target, process)
    if not check_frame(thread.GetFrameAtIndex(1), 'DocumentsCallee', 2001, [('value', '3'), ('tripled', '9')]):
        return
    if not check_file(thread.GetFrameAtIndex(1), 'WasmDebuggingRedirected.cs'):
        return
    if not check_frame(thread.GetFrameAtIndex(2), 'TestMultipleDocuments', 15, []):
        return
    if not check_file(thread.GetFrameAtIndex(2), 'WasmDebuggingDocuments.cs'):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestMultipleDocuments', 16, [('result', '10')]):
        return
    if not check_file(thread.GetSelectedFrame(), 'WasmDebuggingDocuments.cs'):
        return

    continue_process(target, process)
    if not check_frame(thread.GetSelectedFrame(), 'TestMultipleDocuments', 3001, [('result', '11')]):
        return
    if not check_file(thread.GetSelectedFrame(), 'WasmDebuggingRedirected.cs'):
        return
    pass_test()

def check_file(frame, file_name):
    actual_file_name = frame.line_entry.file.basename
    if actual_file_name != file_name:
        fail_test(f'unexpected file: "{actual_file_name}" (expected "{file_name}")')
        return False
    return True

def check_frame(frame, function_name, line, expected_values):
    print(f'Inspecting: {frame}')
    if function_name not in (frame.GetFunctionName() or '') or frame.line_entry.line != line:
        fail_test(f'unexpected location: "{frame.GetFunctionName()}" at line {frame.line_entry.line} (expected "{function_name}" at line {line})')
        return False
    for (name, value) in expected_values:
        actual_value_as_string = frame.GetValueForVariablePath(name).GetValue()
        if actual_value_as_string != value:
            fail_test(f'unexpected "{name}": "{actual_value_as_string}" (expected "{value}")')
            return False
    return True

all_tests_passed = True
current_test_name = None

def start_test(name):
    global current_test_name
    current_test_name = name
    print(f'== [{name}] started')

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

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;

namespace System.Diagnostics
{
    public partial class StackFrame
    {
        private unsafe void BuildStackFrameViaNativeUnwind(int _, bool needFileInfo)
        {
            InitializeForIpAddress(IntPtr.Zero, needFileInfo);
        }

        private void InitializeMethodNameForNativeUnwind()
        {
            _methodName ??= UnknownStackFrameString;
        }

#pragma warning disable CA1822 // Member 'AppendWasmFunctionOffset' does not access instance data and can be marked as static
        private void AppendWasmFunctionOffset(StringBuilder _)
#pragma warning restore CA1822
        {
        }
    }
}

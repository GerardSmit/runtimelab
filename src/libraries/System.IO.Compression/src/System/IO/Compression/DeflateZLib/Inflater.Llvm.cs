// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace System.IO.Compression
{
    // NAOT-LLVM: with "WasmUseBrowserCompression", zlib is replaced by the CompressionStream of the host, which holds back
    // its output until it is finished. The callers tell it at the end of the input, which the zlib API otherwise has no
    // way to say, by inflating with "Z_FINISH". The switch is off unless the build turns it on, so nothing changes (and
    // the trimmer removes the code) otherwise.
    internal sealed partial class Inflater
    {
        [FeatureSwitchDefinition("System.IO.Compression.UseBrowserCompression")]
        internal static bool FinishAtEndOfInput =>
            AppContext.TryGetSwitch("System.IO.Compression.UseBrowserCompression", out bool isEnabled) && isEnabled;

        /// <summary>
        /// Called when the input has ended: returns the output that is left, without waiting for more input.
        /// </summary>
        public unsafe int InflateAtEndOfInput(Span<byte> destination)
        {
            if (!FinishAtEndOfInput || _finished || destination.Length == 0)
                return 0;

            fixed (byte* bufPtr = &MemoryMarshal.GetReference(destination))
            {
                if (ReadInflateOutput(bufPtr, destination.Length, ZLibNative.FlushCode.Finish, out int bytesRead) == ZLibNative.ErrorCode.StreamEnd)
                {
                    _finished = true;
                }
                return bytesRead;
            }
        }
    }
}

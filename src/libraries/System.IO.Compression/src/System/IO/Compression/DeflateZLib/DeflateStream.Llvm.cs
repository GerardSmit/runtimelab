// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading;
using System.Threading.Tasks;

namespace System.IO.Compression
{
    // NAOT-LLVM: see "Inflater.FinishAtEndOfInput".
    public partial class DeflateStream
    {
        // Returns whether it got output, which is then in "bytesRead".
        private bool InflateAtEndOfInput(Span<byte> buffer, out int bytesRead)
        {
            bytesRead = 0;
            return Inflater.FinishAtEndOfInput && !buffer.IsEmpty && (bytesRead = _inflater!.InflateAtEndOfInput(buffer)) != 0;
        }

        private static void CopyOutputAtEndOfInput(Inflater inflater, Stream destination, byte[] buffer)
        {
            if (!Inflater.FinishAtEndOfInput)
                return;

            int count;
            while ((count = inflater.InflateAtEndOfInput(buffer)) > 0)
            {
                destination.Write(buffer, 0, count);
            }
        }

        private static async Task CopyOutputAtEndOfInputAsync(Inflater inflater, Stream destination, byte[] buffer, CancellationToken cancellationToken)
        {
            if (!Inflater.FinishAtEndOfInput)
                return;

            int count;
            while ((count = inflater.InflateAtEndOfInput(buffer)) > 0)
            {
                await destination.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, count), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

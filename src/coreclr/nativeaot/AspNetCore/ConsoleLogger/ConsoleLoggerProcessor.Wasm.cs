// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.Extensions.Logging.Console
{
    // Writes each message when it is logged. The original has a queue and a thread that empties it, which a WebAssembly
    // application without threads cannot start.
    internal sealed class ConsoleLoggerProcessor : IDisposable
    {
        private int _maxQueuedMessages;
        private ConsoleLoggerQueueFullMode _fullMode;

        // The options of the queue have no effect, but wrong values stay an error.
        public int MaxQueueLength
        {
            get => _maxQueuedMessages;
            set => _maxQueuedMessages = value > 0 ? value
                : throw new ArgumentOutOfRangeException(SR.Format(SR.MaxQueueLengthBadValue, nameof(value)));
        }

        public ConsoleLoggerQueueFullMode FullMode
        {
            get => _fullMode;
            set => _fullMode = value is ConsoleLoggerQueueFullMode.Wait or ConsoleLoggerQueueFullMode.DropWrite ? value
                : throw new ArgumentOutOfRangeException(SR.Format(SR.QueueModeNotSupported, nameof(value)));
        }

        public IConsole Console { get; }
        public IConsole ErrorConsole { get; }

        public ConsoleLoggerProcessor(IConsole console, IConsole errorConsole, ConsoleLoggerQueueFullMode fullMode, int maxQueueLength)
        {
            FullMode = fullMode;
            MaxQueueLength = maxQueueLength;
            Console = console;
            ErrorConsole = errorConsole;
        }

        public void EnqueueMessage(LogMessageEntry message)
        {
            try
            {
                (message.LogAsError ? ErrorConsole : Console).Write(message.Message);
            }
            catch
            {
                // As in the original, a console that fails does not stop the application.
            }
        }

        public void Dispose()
        {
        }
    }
}

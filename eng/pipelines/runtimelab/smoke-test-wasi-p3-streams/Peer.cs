// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Test.Streams;

// The implementation of the interface in world.wit, which Client.cs tests.
[WitExport]
internal class Peer : IPeer
{
    private static uint s_disposedSources;
    private static uint s_cancelledCalls;
    private static uint s_liveTokens;

    private sealed class Token : IPeer.Token
    {
        private readonly uint _id;

        public Token(uint id)
        {
            _id = id;
            s_liveTokens++;
        }

        public override uint Id() => _id;

        protected override void Dispose(bool disposing) => s_liveTokens--;
    }

    // A stream that changes what it reads from another one, and disposes it.
    private sealed class UpperStream(Stream source) : ReadOnlyStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await source.ReadAsync(buffer, cancellationToken);
            for (int i = 0; i < count; i++)
            {
                buffer.Span[i] = (byte)char.ToUpperInvariant((char)buffer.Span[i]);
            }
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            source.Dispose();
            s_disposedSources++;
        }
    }

    private sealed class BrokenStream : ReadOnlyStream
    {
        private bool _started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_started)
            {
                throw new InvalidOperationException("The source of the peer is broken");
            }
            _started = true;
            return Encoding.UTF8.GetBytes("start", buffer.Span);
        }

        protected override void Dispose(bool disposing) => s_disposedSources++;
    }

    public static Task<Stream> UpperAsync(Stream text, CancellationToken cancellationToken) => Task.FromResult<Stream>(new UpperStream(text));

    public static Task<(IAsyncEnumerable<IPeer.Item>, Task<uint>)> ItemsAsync(uint count, CancellationToken cancellationToken)
    {
        return Task.FromResult((Create(), Count()));

        async IAsyncEnumerable<IPeer.Item> Create()
        {
            try
            {
                for (uint i = 0; i < count && count <= 100; i++)
                {
                    yield return new IPeer.Item($"item {i}", ["tag", new string('x', 100)], i);
                }
            }
            finally
            {
                s_disposedSources++;
            }
        }

        async Task<uint> Count()
        {
            await Task.Yield();
            return count <= 100 ? count : throw new WitException<IPeer.Problem>(IPeer.Problem.NotFound);
        }
    }

    public static async Task<string[]> CollectAsync(IAsyncEnumerable<IPeer.Item> items, CancellationToken cancellationToken)
    {
        List<string> names = new List<string>();
        await foreach (IPeer.Item item in items)
        {
            names.Add($"{item.Name} {item.Number} {string.Join(",", item.Tags)}");
        }
        return names.Count != 0 ? names.ToArray() : throw new WitException<IPeer.Problem>(IPeer.Problem.Refused);
    }

    public static async Task<ulong> SumAsync(IAsyncEnumerable<uint> numbers, uint limit, CancellationToken cancellationToken)
    {
        ulong sum = 0;
        uint count = 0;
        await foreach (uint number in numbers)
        {
            sum += number;
            if (++count == limit)
            {
                break;
            }
        }
        return sum;
    }

    public static async Task<IAsyncEnumerable<IPeer.Token>> TokensAsync(uint count, CancellationToken cancellationToken)
    {
        await Task.Delay(1, cancellationToken);
        return Create();

        async IAsyncEnumerable<IPeer.Token> Create()
        {
            for (uint i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return new Token(i);
            }
        }
    }

    public static async Task<string> DescribeAsync(Task<string> value, Task done, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await value;
        }
        catch (WitException<IPeer.Problem> exception)
        {
            text = exception.Error.ToString();
        }
        await done;
        return text;
    }

    public static Task<string> Version() => Task.FromResult("1.0");

    public static Task<string> Silence() => new TaskCompletionSource<string>().Task;

    public static async Task<uint> HangAsync(string name, Stream data, CancellationToken cancellationToken)
    {
        using (data)
        {
            await data.ReadExactlyAsync(new byte[5], cancellationToken);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                s_cancelledCalls++;
                throw;
            }
            return 0;
        }
    }

    public static Task<Stream> BrokenAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new BrokenStream());

    private static readonly List<Task<string>> s_remembered = new();

    public static async Task RememberAsync(Task<string> value, Task<uint> number, IAsyncEnumerable<IPeer.Item> items, IAsyncEnumerable<uint> numbers, Task until, CancellationToken cancellationToken)
    {
        s_remembered.Add(value);
        s_remembered.Add(Convert());
        s_remembered.Add(Join());
        s_remembered.Add(Add());
        await until;

        async Task<string> Convert() => (await number).ToString();

        async Task<string> Add()
        {
            uint sum = 0;
            await foreach (uint item in numbers)
            {
                sum += item;
            }
            return sum.ToString();
        }

        async Task<string> Join()
        {
            StringBuilder names = new StringBuilder();
            await foreach (IPeer.Item item in items)
            {
                names.Append(item.Name).Append(';');
            }
            return names.ToString();
        }
    }

    public static void RememberValue(Task<string> value) => s_remembered.Add(value);

    public static async Task<string[]> RecallAsync(CancellationToken cancellationToken)
    {
        string[] result = await Task.WhenAll(s_remembered);
        s_remembered.Clear();
        return result;
    }

    public static IPeer.Counts State() => new IPeer.Counts(s_disposedSources, s_cancelledCalls, s_liveTokens);

    private abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

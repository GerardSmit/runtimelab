// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Text;

// NAOT-LLVM: the threadless xunit runner of XHarness can only print the result XML to stdout, as one line of
// base64 that the XHarness CLI decodes. NativeAOT runs the WASI tests on wasmtime without the XHarness CLI, so
// nothing decodes that line, and printing it (about 1 MB for a large test project) is slow for whatever reads
// the output. This writer takes the line out of stdout and writes the XML to the file the XHarness CLI would
// have written, in the directory that the run script preopens.
internal sealed class WasiTestResultsFile : TextWriter
{
    private const string StartTag = "STARTRESULTXML ";
    private const string EndTag = " ENDRESULTXML";

    public const string Directory = "xharness-output";
    public const string FilePath = Directory + "/testResults.xml";

    private readonly TextWriter _out;

    private WasiTestResultsFile(TextWriter output) => _out = output;

    public static void Install()
    {
        // Do not leave the results of an earlier run behind if this run does not get to write its own.
        if (File.Exists(FilePath))
        {
            File.Delete(FilePath);
        }


        Console.SetOut(new WasiTestResultsFile(Console.Out));
    }

    public override Encoding Encoding => _out.Encoding;

    public override void Write(char value) => _out.Write(value);
    public override void Write(char[] buffer, int index, int count) => _out.Write(buffer, index, count);
    public override void Write(ReadOnlySpan<char> buffer) => _out.Write(buffer);
    public override void Write(string? value) => _out.Write(value);
    public override void WriteLine() => _out.WriteLine();
    public override void WriteLine(ReadOnlySpan<char> buffer) => _out.WriteLine(buffer);
    public override void Flush() => _out.Flush();

    public override void WriteLine(string? value)
    {
        if (value is not null && value.StartsWith(StartTag, StringComparison.Ordinal) && value.EndsWith(EndTag, StringComparison.Ordinal))
        {
            // "STARTRESULTXML <size> <base64> ENDRESULTXML"
            string[] parts = value.Split(' ');
            if (parts.Length == 4)
            {
                byte[] xml = Convert.FromBase64String(parts[2]);
                System.IO.Directory.CreateDirectory(Directory);
                File.WriteAllBytes(FilePath, xml);
                _out.WriteLine($"Wrote {xml.Length} of {parts[1]} bytes of RESULTXML to {FilePath}");
                return;
            }
        }

        _out.WriteLine(value);
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Framework;
using Task = Microsoft.Build.Utilities.Task;

namespace Build.Tasks
{
    /// <summary>
    /// Returns the directory of a WASI SDK in the cache of the user, and downloads the SDK into it first if it is not there.
    /// The directory of an SDK appears in the cache with one rename, after the archive passed its hash check and was
    /// extracted, so a build which is cut off leaves nothing that a later build would use.
    /// </summary>
    public class AcquireWasiSdk : Task, ICancelableTask
    {
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();

        /// <summary>The major version of the SDK, such as "33".</summary>
        [Required]
        public string Version { get; set; }

        [Required]
        public string CacheDirectory { get; set; }

        /// <summary>
        /// The archives which can be downloaded: the identity is the file name, "wasi-sdk-(version)-(host).tar.gz", with
        /// the metadata "Sha256" and "Size". The metadata "Url" replaces the address of the release on GitHub.
        /// </summary>
        [Required]
        public ITaskItem[] Archives { get; set; }

        public bool AllowDownload { get; set; }

        /// <summary>The directory of the SDK, or empty if it is not in the cache and downloading is not allowed.</summary>
        [Output]
        public string SdkDirectory { get; set; }

        public void Cancel() => _cancellation.Cancel();

        public override bool Execute()
        {
            SdkDirectory = "";

            string host = GetHostName();
            ITaskItem archive = host is null ? null : Archives.FirstOrDefault(item =>
                item.ItemSpec.StartsWith($"wasi-sdk-{Version}.", StringComparison.Ordinal) &&
                item.ItemSpec.EndsWith($"-{host}.tar.gz", StringComparison.Ordinal));
            if (archive is null)
            {
                Log.LogMessage(MessageImportance.Low, $"There is no WASI SDK {Version} to download for this machine.");
                return true;
            }

            string name = archive.ItemSpec.Substring(0, archive.ItemSpec.Length - ".tar.gz".Length);
            string directory = Path.Combine(Path.GetFullPath(CacheDirectory), name);
            if (!Directory.Exists(directory))
            {
                if (!AllowDownload)
                {
                    return true;
                }

                try
                {
                    Download(archive, directory);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Log.LogError($"Downloading WASI SDK {Version} to '{directory}' failed: {e.Message}");
                    return false;
                }
            }

            SdkDirectory = directory;
            return !Log.HasLoggedErrors;
        }

        private void Download(ITaskItem archive, string directory)
        {
            string cache = Path.GetDirectoryName(directory);
            Directory.CreateDirectory(cache);

            // Builds which run at the same time download once. The system releases the file if a build is killed.
            using FileStream cacheLock = LockFile(directory + ".lock");
            if (Directory.Exists(directory))
            {
                return;
            }

            string temporary = Path.Combine(cache, "tmp-" + Path.GetRandomFileName());
            Directory.CreateDirectory(temporary);
            try
            {
                string url = archive.GetMetadata("Url");
                if (url.Length == 0)
                {
                    string major = archive.ItemSpec.Split('-')[2].Split('.')[0];
                    url = $"https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-{major}/{archive.ItemSpec}";
                }

                long megabytes = long.TryParse(archive.GetMetadata("Size"), out long size) ? size / (1024 * 1024) : 0;
                Log.LogMessage(MessageImportance.High, $"Downloading WASI SDK {Version} ({megabytes} MB) from {url} to '{directory}'. This happens once. Set IlcWasiSdkDownload=false to turn it off.");

                string file = Path.Combine(temporary, archive.ItemSpec);
                Fetch(url, file);

                string expected = archive.GetMetadata("Sha256");
                string actual = GetSha256(file);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"The SHA-256 of '{url}' is {actual}, and not the expected {expected}.");
                }

                Extract(temporary, archive.ItemSpec);

                string extracted = Path.Combine(temporary, Path.GetFileName(directory));
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.Move(extracted, directory);
                        break;
                    }
                    // Virus scanners keep new files open for a while.
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
                    {
                        _cancellation.Token.WaitHandle.WaitOne(1000);
                        _cancellation.Token.ThrowIfCancellationRequested();
                    }
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(temporary, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.LogMessage(MessageImportance.Low, $"'{temporary}' could not be removed: {e.Message}");
                }
            }
        }

        private FileStream LockFile(string path)
        {
            for (bool first = true; ; first = false)
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    if (first)
                    {
                        Log.LogMessage(MessageImportance.High, $"Waiting for another build which holds '{path}'.");
                    }

                    _cancellation.Token.WaitHandle.WaitOne(1000);
                    _cancellation.Token.ThrowIfCancellationRequested();
                }
            }
        }

        private void Fetch(string url, string file)
        {
            // A path of the file system, which the tests use.
            if (File.Exists(url))
            {
                File.Copy(url, file);
                return;
            }

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    FetchAsync(url, file).GetAwaiter().GetResult();
                    return;
                }
                catch (Exception e) when (e is IOException or HttpRequestException && attempt < 4)
                {
                    Log.LogMessage(MessageImportance.High, $"Downloading {url} failed, trying again: {e.Message}");
                    _cancellation.Token.WaitHandle.WaitOne(5000);
                    _cancellation.Token.ThrowIfCancellationRequested();
                }
            }
        }

        private async System.Threading.Tasks.Task FetchAsync(string url, string file)
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, _cancellation.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using Stream source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var target = new FileStream(file, FileMode.Create, FileAccess.Write);
            await source.CopyToAsync(target, 81920, _cancellation.Token).ConfigureAwait(false);
        }

        private static string GetSha256(string file)
        {
            using var sha256 = SHA256.Create();
            using FileStream stream = File.OpenRead(file);
            return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private void Extract(string directory, string archive)
        {
            // The "tar" of Windows, and not another one of the path, which may read "C:" as the name of a host.
            string tar = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe")
                : "tar";

            var start = new ProcessStartInfo(tar, $"-xzf \"{archive}\"")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process process = Process.Start(start);
            while (!process.WaitForExit(500))
            {
                if (_cancellation.IsCancellationRequested)
                {
                    process.Kill();
                    process.WaitForExit();
                    _cancellation.Token.ThrowIfCancellationRequested();
                }
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"'{tar}' failed to extract '{archive}' with exit code {process.ExitCode}.");
            }
        }

        private static string GetHostName()
        {
            string architecture = RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => "x86_64",
                Architecture.Arm64 => "arm64",
                _ => null,
            };
            string system = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos"
                : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
                : null;
            return architecture is null || system is null ? null : $"{architecture}-{system}";
        }
    }
}

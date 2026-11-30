using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using StageKit;

namespace NetSonar.Avalonia.Extensions;

internal static class ProcessExecution
{
    internal static ProcessStartInfo CreateStartInfo(
        string executable,
        IEnumerable<string> arguments
    ) =>
        new(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

    /// <summary>
    /// Runs the process to completion and returns its standard output. Fails on a non-zero exit code or on any
    /// standard error output.
    /// </summary>
    internal static async Task<string> CaptureOutputAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken = default
    )
    {
        var result = await RunAndCaptureAsync(startInfo, cancellationToken).ConfigureAwait(false);
        EnsureSucceeded(result.ExitStatus.ExitCode, result.StandardError);
        return result.StandardOutput;
    }

    /// <summary>
    /// Runs the process to completion and returns the first line of its standard output. Only a non-zero exit code
    /// fails: standard error is ignored, so warnings printed by the tool do not discard a valid answer.
    /// </summary>
    internal static async Task<string?> CaptureFirstLineAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken = default
    )
    {
        var result = await RunAndCaptureAsync(startInfo, cancellationToken).ConfigureAwait(false);
        var exitCode = result.ExitStatus.ExitCode;
        if (exitCode != 0)
        {
            throw new ProcessExecutionException(exitCode, result.StandardError.TrimEnd('\r', '\n'));
        }

        using var reader = new StringReader(result.StandardOutput);
        return reader.ReadLine();
    }

    private static async Task<ProcessTextOutput> RunAndCaptureAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await Process
            .RunAndCaptureTextAsync(startInfo, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static Process Start(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Can't start process: {Describe(startInfo)}");
    }

    /// <summary>
    /// Formats the command line of <paramref name="startInfo"/> for logs and error messages.
    /// </summary>
    internal static string Describe(ProcessStartInfo startInfo)
    {
        var arguments = startInfo.ArgumentList.Count > 0
            ? string.Join(' ', startInfo.ArgumentList)
            : startInfo.Arguments;
        return arguments.Length == 0 ? startInfo.FileName : $"{startInfo.FileName} {arguments}";
    }

    internal static void EnsureSucceeded(int exitCode, string standardError)
    {
        // The single-output commands historically fail when the child writes to stderr, even on exit code zero.
        if (exitCode != 0 || standardError.Length != 0)
        {
            throw new ProcessExecutionException(exitCode, standardError.TrimEnd('\r', '\n'));
        }
    }

    /// <summary>
    /// Kills the process if it is still running. Never throws, because it runs from <c>finally</c> blocks where a
    /// failure would replace the exception that caused the stop.
    /// </summary>
    internal static async Task StopAsync(Process process, bool entireProcessTree = false)
    {
        if (process.HasExited)
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return;
        }
        catch (Exception e) when (e is Win32Exception or AggregateException or InvalidOperationException)
        {
            // The process is already terminating, or a descendant (for example an elevated child) could not be
            // killed. Waiting could hang if the process itself survived, so log and give up.
            UnhandledExceptions.HandleSafeException(e, $"{nameof(ProcessExecution)}.{nameof(StopAsync)}");
            return;
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
    }
}

internal sealed class ProcessExecutionException(int exitCode, string standardError)
    : Exception($"Process returns error, ExitCode:{exitCode}{Environment.NewLine}{standardError}")
{
    public int ExitCode { get; } = exitCode;

    public string StandardError { get; } = standardError;
}

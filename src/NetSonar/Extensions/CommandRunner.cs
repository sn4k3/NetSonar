using Avalonia.Controls.Notifications;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using StageKit.Primitives.Extensions;
using StageKit.Primitives.System;
using ZLinq;
using ZLogger;

namespace NetSonar.Avalonia.Extensions;

public record CommandToast
{
    public string? Title { get; init; }
    public bool ShowOnlySuccessGenericMessage { get; init; }
    public string SuccessGenericMessage { get; init; } = App.Localization["Operation.Success"];
    public string? ErrorGenericMessage { get; init; }

    public CommandToast()
    {
    }

    public CommandToast(string? title, string? successGenericMessage = null, string? errorGenericMessage = null)
    {
        Title = title;
        SuccessGenericMessage = successGenericMessage ?? App.Localization["Operation.Success"];
        ErrorGenericMessage = errorGenericMessage;
    }
}

public static class CommandRunner
{
    /// <summary>
    /// The bundled gsudo executable, resolved against the application directory so it does not depend on the
    /// current working directory.
    /// </summary>
    public static string GsudoExecutablePath { get; } =
        Path.Combine(AppContext.BaseDirectory, "binaries", "gsudo", "gsudo.exe");

    /// <summary>
    /// Builds the start information that runs a program, optionally through the platform elevation helper, while
    /// keeping its standard output and error capturable.
    /// </summary>
    /// <param name="executable">The executable path.</param>
    /// <param name="arguments">The arguments, passed as a list so no shell quoting is required.</param>
    /// <param name="requireElevation">
    /// <see langword="true"/> to request administrator privileges. Ignored when the process is already privileged.
    /// </param>
    /// <param name="prompt">The reason shown on the macOS authorization prompt.</param>
    /// <returns>The start information for the redirected process.</returns>
    /// <remarks>
    /// Windows uses the bundled gsudo and Linux uses <c>pkexec</c>; both relay the child output to the redirected
    /// pipes, so the output stays readable and streamable. macOS uses <c>osascript</c>, which only returns the
    /// command output once the command completes, so an elevated macOS run produces no intermediate output.
    /// </remarks>
    public static ProcessStartInfo CreateStartInfo(
        string executable,
        IEnumerable<string> arguments,
        bool requireElevation = false,
        string? prompt = null)
    {
        var argumentList = arguments as IReadOnlyList<string> ?? arguments.AsValueEnumerable().ToArray();

        if (requireElevation && Environment.IsPrivilegedProcess) requireElevation = false;

        if (!requireElevation)
        {
            return ProcessExecution.CreateStartInfo(executable, argumentList);
        }

        if (OperatingSystem.IsWindows())
        {
            return ProcessExecution.CreateStartInfo(GsudoExecutablePath, [executable, .. argumentList]);
        }

        if (OperatingSystem.IsMacOS())
        {
            return CreateMacElevatedStartInfo(BuildShellCommand(executable, argumentList), prompt ?? App.Software);
        }

        return ProcessExecution.CreateStartInfo("pkexec", [executable, .. argumentList]);
    }

    private static ProcessStartInfo CreateMacElevatedStartInfo(string shellCommand, string prompt)
    {
        return ProcessExecution.CreateStartInfo(
            "osascript",
            [
                "-e",
                $"do shell script \"{EscapeAppleScript(shellCommand)}\" with prompt \"{EscapeAppleScript(prompt)}\" with administrator privileges",
            ]);
    }

    /// <summary>
    /// Returns true when the platform can elevate a process whose output is captured.
    /// </summary>
    /// <returns><see langword="true"/> when an elevation helper is available.</returns>
    public static bool CanElevate()
    {
        if (Environment.IsPrivilegedProcess) return true;
        if (OperatingSystem.IsWindows()) return File.Exists(GsudoExecutablePath);
        if (OperatingSystem.IsMacOS()) return true;
        return HostSystem.TryFindExecutable("pkexec", out _);
    }

    private static string BuildShellCommand(string executable, IReadOnlyList<string> arguments)
    {
        var builder = new StringBuilder(executable.QuoteShell());
        foreach (var argument in arguments)
        {
            builder.Append(' ').Append(argument.QuoteShell());
        }

        return builder.ToString();
    }

    private static string EscapeAppleScript(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static ProcessStartInfo CreateCommandStartInfo(string command)
    {
        // Existing command strings contain an executable followed by its raw arguments.
        command = command.Trim();
        var separator = command.IndexOf(' ');
        var executable = separator < 0 ? command : command[..separator];
        var startInfo = ProcessExecution.CreateStartInfo(executable, []);
        if (separator >= 0)
        {
            startInfo.Arguments = command[(separator + 1)..];
        }

        return startInfo;
    }

    private static ProcessStartInfo CreateGsudoStartInfo(string rawArguments)
    {
        // gsudo receives the whole command line as raw arguments; the executable path may contain spaces, so it is
        // set as FileName rather than prefixed to the command string.
        var startInfo = ProcessExecution.CreateStartInfo(GsudoExecutablePath, []);
        startInfo.Arguments = rawArguments.Trim();
        return startInfo;
    }

    private static void ShowCommandFailure(CommandToast toast, string message, int exitCode)
    {
        if (!string.IsNullOrWhiteSpace(toast.ErrorGenericMessage))
        {
            message = $"{toast.ErrorGenericMessage}{Environment.NewLine}{message}";
        }

        App.ShowExceptionToast(toast.Title, $"{message} ({exitCode})");
    }

    public static Task<bool> ExecuteHandled(string command, CommandToast toast, bool requireAdminRights = false)
    {
        return ExecuteHandled([command], toast, requireAdminRights);
    }

    public static async Task<bool> ExecuteHandled(IEnumerable<string> commands, CommandToast toast, bool requireAdminRights = false)
    {
        var commandList = commands as string[] ?? commands.AsValueEnumerable().ToArray();
        if (commandList.Length == 0) return false;

        var stdBuffered = new List<string>();
        var errorBuffered = new List<string>();

        var currentStdBuffered = new List<string>();

        if (requireAdminRights && Environment.IsPrivilegedProcess) requireAdminRights = false;

        bool success = true;
        bool gsudoCache = false;
        ProcessStartInfo[] startInfos;

        if (requireAdminRights && OperatingSystem.IsWindows())
        {
            startInfos = commandList.AsValueEnumerable().Select(CreateGsudoStartInfo).ToArray();
        }
        else if (requireAdminRights && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
        {
            // Run every command in one elevated shell so the user authorizes once. The arguments are passed as a
            // list, so the commands keep their own quoting.
            var shellCommand = string.Join(" && ", commandList.AsValueEnumerable().Select(command => command.Trim()));
            if (OperatingSystem.IsMacOS())
            {
                startInfos = [CreateMacElevatedStartInfo(shellCommand, $"{App.Software} - {toast.Title ?? "Elevated action"}")];
            }
            else
            {
                if (!HostSystem.TryFindExecutable("pkexec", out _))
                {
                    App.ShowToast(NotificationType.Error, toast.Title, App.Localization["Operation.SudoRequired"]);
                    return false;
                }

                startInfos = [ProcessExecution.CreateStartInfo("pkexec", ["bash", "-c", shellCommand])];
            }
        }
        else
        {
            startInfos = commandList.AsValueEnumerable().Select(CreateCommandStartInfo).ToArray();
        }

        if (requireAdminRights)
        {
            if (OperatingSystem.IsWindows())
            {
                if (commandList.Length > 1)
                {
                    try
                    {
                        App.Logger.ZLogInformation($"Run command: gsudo cache on");
                        var startInfo = ProcessExecution.CreateStartInfo(GsudoExecutablePath, ["cache", "on"]);
                        var result = await Process.RunAndCaptureTextAsync(startInfo);
                        var exitCode = result.ExitStatus.ExitCode;
                        if (exitCode != 0)
                        {
                            if (exitCode != 999)
                            {
                                ShowCommandFailure(toast, result.StandardError.TrimEnd('\r', '\n'), exitCode);
                            }

                            return false;
                        }

                        gsudoCache = true;
                    }
                    catch (Exception ex)
                    {
                        App.ShowExceptionToast(ex, toast.Title, toast.ErrorGenericMessage);
                        return false;
                    }
                }
            }
        }

        try
        {
            foreach (var startInfo in startInfos)
            {
                try
                {
                    App.Logger.ZLogInformation($"Run command: {ProcessExecution.Describe(startInfo)}");
                    var result = await Process.RunAndCaptureTextAsync(startInfo);
                    currentStdBuffered.Clear();
                    using var standardOutput = new StringReader(result.StandardOutput);
                    while (standardOutput.ReadLine() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        currentStdBuffered.Add(line);
                        if (stdBuffered.Count == 0 || stdBuffered[^1] != line)
                        {
                            stdBuffered.Add(line);
                        }
                    }

                    using var standardError = new StringReader(result.StandardError);
                    while (standardError.ReadLine() is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            errorBuffered.Add(line);
                        }
                    }

                    var exitCode = result.ExitStatus.ExitCode;
                    if (exitCode == 0) continue;

                    success = false;
                    if (OperatingSystem.IsWindows() && exitCode == 999)
                        break; // Cancelled by user
                    if (requireAdminRights && errorBuffered.Count > 0)
                    {
                        if (OperatingSystem.IsMacOS() && exitCode == 1 && errorBuffered[^1].EndsWith("(-128)"))
                            break;
                        if (OperatingSystem.IsLinux() && exitCode == 126)
                            break;
                    }

                    var message = string.Join(
                        Environment.NewLine,
                        errorBuffered.Count > 0 ? errorBuffered : currentStdBuffered
                    );
                    ShowCommandFailure(toast, message, exitCode);
                    break;
                }
                catch (Exception ex)
                {
                    success = false;
                    App.ShowExceptionToast(ex, toast.Title, toast.ErrorGenericMessage);
                    break;
                }
            }
        }
        finally
        {
            if (gsudoCache)
            {
                try
                {
                    App.Logger.ZLogInformation($"Run command: gsudo cache off");
                    var startInfo = ProcessExecution.CreateStartInfo(GsudoExecutablePath, ["cache", "off"]);
                    var result = await Process.RunAndCaptureTextAsync(startInfo);
                    if (result.ExitStatus.ExitCode != 0)
                    {
                        App.Logger.ZLogWarning($"gsudo cache off exited with code {result.ExitStatus.ExitCode}");
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.ZLogWarning(ex, $"Unable to disable the gsudo cache");
                }
            }
        }

        if (success)
        {
            var msg = stdBuffered.Count > 0
                      && !toast.ShowOnlySuccessGenericMessage
                      && !stdBuffered[0].Equals("Ok", StringComparison.OrdinalIgnoreCase)
                      && !stdBuffered[0].Equals("Ok.", StringComparison.OrdinalIgnoreCase)
                ? string.Join(Environment.NewLine, stdBuffered)
                : toast.SuccessGenericMessage;
            App.ShowToast(NotificationType.Success, toast.Title, msg);
        }

        return success;
    }
}

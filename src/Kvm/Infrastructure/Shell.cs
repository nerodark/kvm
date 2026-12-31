using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Kvm.Infrastructure;

/// <summary>Runs external commands without a shell (avoids the quoting/injection issues of the Crystal version).</summary>
public static class Shell
{
    private static readonly ILogger Log = KvmLog.For("shell");

    public sealed record Result(int ExitCode, string Output)
    {
        public bool Success => ExitCode == 0;
    }

    public static Result Run(string fileName, params string[] args) => Execute(null, fileName, args);

    /// <summary>Runs a command and writes its standard output to <paramref name="outputPath"/>.</summary>
    public static Result RunToFile(string outputPath, string fileName, params string[] args) => Execute(outputPath, fileName, args);

    /// <summary>Starts a long-running process and returns its PID.</summary>
    public static int? Spawn(string fileName, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);
        return process?.Id;
    }

    private static Result Execute(string? outputPath, string fileName, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new Result(-1, $"Failed to start {fileName}");
            }

            var stderrTask = process.StandardError.ReadToEndAsync();
            string stdout;
            if (outputPath is null)
            {
                stdout = process.StandardOutput.ReadToEnd();
            }
            else
            {
                using (var output = File.Create(outputPath))
                {
                    process.StandardOutput.BaseStream.CopyTo(output);
                }

                stdout = string.Empty;
            }

            process.WaitForExit();
            return new Result(process.ExitCode, stdout + stderrTask.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            Log.LogDebug("Command {Command} failed: {Message}", fileName, ex.Message);
            return new Result(-1, ex.Message);
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PerformanceTracker.Infrastructure.Logging;

public sealed record T3ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public interface IT3ProcessRunner
{
    Task<T3ProcessResult> RunAsync(string cliPath, IReadOnlyList<string> arguments, string? workingDirectory,
        string? standardInput, CancellationToken cancellationToken);
}

/// <summary>Runs the T3 CLI with redirected UTF-8 streams and no console window.</summary>
public sealed class T3ProcessRunner : IT3ProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public async Task<T3ProcessResult> RunAsync(string cliPath, IReadOnlyList<string> arguments,
        string? workingDirectory, string? standardInput, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProcessStartInfo start = CreateStartInfo(cliPath, arguments, workingDirectory);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start the T3 Code CLI.");
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            Task<IOException?> input = WriteInputAsync(process.StandardInput, standardInput, cancellationToken);
            await Task.WhenAll(stdout, stderr, input, process.WaitForExitAsync(cancellationToken))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode == 0 && await input.ConfigureAwait(false) is { } writeError)
            {
                throw writeError;
            }

            return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                // The CLI may have already exited while the streams were closing.
            }

            throw;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string cliPath, IReadOnlyList<string> arguments, string? workingDirectory)
    {
        ProcessStartInfo start = new(cliPath)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            WorkingDirectory = workingDirectory ?? string.Empty
        };
        string extension = Path.GetExtension(cliPath);
        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            // Expand each value once inside quotes, with delayed expansion disabled. This keeps
            // spaces, ampersands and literal percent signs in paths and options out of cmd syntax.
            List<string> tokens = [];
            AddShellToken(cliPath);
            foreach (string argument in arguments)
            {
                AddShellToken(argument + new string('\\', argument.Length - argument.TrimEnd('\\').Length));
            }

            start.Arguments = $"/d /v:off /s /c \"{string.Join(' ', tokens)}\"";

            void AddShellToken(string value)
            {
                if (value.AsSpan().ContainsAny("\"\r\n\0"))
                {
                    throw new ArgumentException("T3 CLI arguments passed through a Windows command script cannot contain quotes or line breaks.");
                }

                string variable = "PERFORMANCE_TRACKER_T3_ARG_" + tokens.Count.ToString(CultureInfo.InvariantCulture);
                start.Environment[variable] = value;
                tokens.Add($"\"%{variable}%\"");
            }
        }
        else
        {
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
        }

        return start;
    }

    private static async Task<IOException?> WriteInputAsync(StreamWriter writer, string? text, CancellationToken cancellationToken)
    {
        try
        {
            using (writer)
            {
                if (text is not null)
                {
                    // Write directly to the pipe so closing stdin never flushes a pending prompt.
                    await writer.BaseStream.WriteAsync(Utf8.GetBytes(text), cancellationToken).ConfigureAwait(false);
                }
            }

            return null;
        }
        catch (IOException exception)
        {
            return exception;
        }
    }
}

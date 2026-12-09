using System.ComponentModel;
using System.Diagnostics;

namespace BDTool.Orchestration.Workbench;

internal sealed class OpenCodeModelCatalog
{
    private readonly object _gate = new();
    private long _updated;
    private (string[] Models, string? Error) _snapshot;

    public (string[] Models, string? Error) Get(string executable, string directory, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_updated != 0 && Stopwatch.GetElapsedTime(_updated) < TimeSpan.FromSeconds(30))
                return _snapshot;

            try
            {
                _snapshot = (ReadAsync(executable, directory, cancellationToken).GetAwaiter().GetResult(), null);
                if (_snapshot.Models.Length == 0)
                    _snapshot = ([], "OpenCode 未列出可选模型。");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _snapshot = ([], "读取 OpenCode 模型列表超时。");
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
            {
                _snapshot = ([], $"无法读取 OpenCode 模型列表：{ex.Message}");
            }
            _updated = Stopwatch.GetTimestamp();
            return _snapshot;
        }
    }

    private static async Task<string[]> ReadAsync(string executable, string directory, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var process = Process.Start(CliAgentLocator.CreateProcessStartInfo(executable, ["models"], directory))
            ?? throw new InvalidOperationException("无法启动 opencode models。");
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, drain).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"opencode models 退出码 {process.ExitCode}。");
            return output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(IsModelId).Distinct(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            CliAgentLocator.TryKillProcessTree(process);
        }
    }

    internal static bool IsModelId(string value) => value.IndexOf('/') > 0 && !value.EndsWith('/')
        && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
}

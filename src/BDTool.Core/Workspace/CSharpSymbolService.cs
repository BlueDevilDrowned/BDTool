using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Workspace;
using BDTool.Core.IO;

namespace BDTool.Core.Workspace;

/// <summary>
/// Stage 23.1 C# 词法级符号检索与安全跨文件重命名服务。
/// 仅依赖 BCL 与 BDTool.Core 安全原语（PathPolicy、KeyedFileLock、AtomicFile）。
/// </summary>
public sealed class CSharpSymbolService : IWorkspaceCSharpSymbolService
{
    private const long MaxFileBytes = 1024L * 1024L;

    private static readonly Regex s_identifierRegex = new(
        "^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> s_excludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".bdtool",
        "Library",
        "Temp",
        "obj",
        "bin",
        "Logs",
        "UserSettings",
        "node_modules"
    };

    private static readonly EnumerationOptions s_enumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly HashSet<string> s_csharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum",
        "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto",
        "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
        "new", "null", "object", "operator", "out", "override", "params", "private", "protected", "public",
        "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
        "unsafe", "ushort", "using", "virtual", "void", "volatile", "while"
    };

    private static readonly HashSet<string> s_typeKeywords = new(StringComparer.Ordinal)
    {
        "class", "struct", "interface", "record", "enum"
    };

    private static readonly HashSet<string> s_modifierKeywords = new(StringComparer.Ordinal)
    {
        "public", "private", "protected", "internal", "static", "sealed", "abstract",
        "partial", "readonly", "ref", "new", "unsafe", "file", "required", "volatile",
        "const", "override", "virtual", "extern", "async", "scoped"
    };

    public async Task<WorkspaceSymbolsData> FindSymbolsAsync(
        WorkspaceSymbolsRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new WorkspaceException(ErrorCodes.InvalidArgument, "workspace.symbols 请求不能为空。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var action = (request.Action ?? "definitions").Trim().ToLowerInvariant();
        if (action is not ("definitions" or "references" or "members"))
        {
            throw new WorkspaceException(
                ErrorCodes.InvalidArgument,
                "action 仅支持 definitions、references 或 members。");
        }

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new WorkspaceException(ErrorCodes.InvalidArgument, "query 不能为空。");
        }

        if (request.MaxResults <= 0)
        {
            throw new WorkspaceException(ErrorCodes.InvalidArgument, "maxResults 必须大于 0。");
        }

        var query = request.Query.Trim();
        var glob = GlobMatcher.Parse(string.IsNullOrEmpty(request.Glob) ? "**/*.cs" : request.Glob);
        var projectRoot = ResolveExistingProjectRoot(request.ProjectPath);
        var files = WalkCSharpFiles(projectRoot, glob, cancellationToken);

        var definitions = new List<WorkspaceSymbolDefinition>();
        var references = new List<WorkspaceSymbolReference>();
        var scannedFiles = 0;
        var truncated = false;
        var maxResults = request.MaxResults;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var read = await TryReadSafeUtf8Async(projectRoot, file.AbsolutePath, cancellationToken)
                .ConfigureAwait(false);
            if (!read.Success)
            {
                continue;
            }

            scannedFiles++;
            var lines = SplitLines(read.Text);
            var tokens = CSharpLexer.Tokenize(read.Text);

            if (action == "references")
            {
                foreach (var token in tokens)
                {
                    if (token.Kind == CsTokenKind.Identifier &&
                        string.Equals(token.Text, query, StringComparison.Ordinal))
                    {
                        if (references.Count >= maxResults)
                        {
                            truncated = true;
                            break;
                        }

                        var lineText = token.LineNumber >= 1 && token.LineNumber <= lines.Length
                            ? lines[token.LineNumber - 1]
                            : string.Empty;
                        references.Add(new WorkspaceSymbolReference
                        {
                            RelativePath = file.RelativePath,
                            LineNumber = token.LineNumber,
                            Column = token.Column,
                            Line = lineText
                        });
                    }
                }

                if (truncated)
                {
                    break;
                }
            }
            else
            {
                var extracted = CSharpDeclarationParser.ExtractDeclarations(
                    read.Text,
                    file.RelativePath,
                    tokens);

                foreach (var def in extracted)
                {
                    var matched = action == "definitions"
                        ? def.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        : IsMemberOfType(def, query);

                    if (!matched)
                    {
                        continue;
                    }

                    if (definitions.Count >= maxResults)
                    {
                        truncated = true;
                        break;
                    }

                    definitions.Add(def);
                }

                if (truncated)
                {
                    break;
                }
            }
        }

        return new WorkspaceSymbolsData
        {
            Action = action,
            Query = query,
            Definitions = definitions,
            References = references,
            Truncated = truncated,
            ScannedFiles = scannedFiles
        };
    }

    public async Task<WorkspaceRenameSymbolData> RenameSymbolAsync(
        WorkspaceRenameSymbolRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new WorkspaceException(ErrorCodes.InvalidArgument, "workspace.rename-symbol 请求不能为空。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var oldName = request.OldName?.Trim() ?? string.Empty;
        var newName = request.NewName?.Trim() ?? string.Empty;

        ValidateIdentifier(oldName, "oldName");
        ValidateIdentifier(newName, "newName");

        if (s_csharpKeywords.Contains(newName))
        {
            throw new WorkspaceException(
                ErrorCodes.InvalidArgument,
                $"newName '{newName}' 是 C# 保留关键字，不能作为重命名目标。");
        }

        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            throw new WorkspaceException(
                ErrorCodes.InvalidArgument,
                "newName 不能与 oldName 相同。");
        }

        var glob = GlobMatcher.Parse(string.IsNullOrEmpty(request.Glob) ? "**/*.cs" : request.Glob);
        var projectRoot = ResolveExistingProjectRoot(request.ProjectPath);
        var expectedMap = NormalizeExpectedShaMap(request.ExpectedFileSha256s);
        var files = WalkCSharpFiles(projectRoot, glob, cancellationToken);

        var candidates = new List<RenameCandidate>();
        var seenExpectedKeys = new HashSet<string>(PathPolicy.PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var totalReplacements = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var read = await TryReadSafeUtf8Async(projectRoot, file.AbsolutePath, cancellationToken)
                .ConfigureAwait(false);

            if (expectedMap is not null && expectedMap.TryGetValue(file.RelativePath, out var expectedSha))
            {
                seenExpectedKeys.Add(file.RelativePath);
                if (!read.Exists)
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"文件 {file.RelativePath} 在重命名前已不存在。");
                }

                if (read.TooLarge)
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"文件 {file.RelativePath} 超过 1 MiB 限制。");
                }

                if (!string.Equals(read.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"文件 {file.RelativePath} 的 SHA-256 与预期不一致。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["relativePath"] = file.RelativePath,
                            ["expectedSha256"] = expectedSha,
                            ["actualSha256"] = read.Sha256
                        });
                }
            }

            if (!read.Success)
            {
                continue;
            }

            var tokens = CSharpLexer.Tokenize(read.Text);
            var matches = new List<CsToken>();
            foreach (var token in tokens)
            {
                if (token.Kind == CsTokenKind.Identifier &&
                    !token.IsVerbatim &&
                    string.Equals(token.Text, oldName, StringComparison.Ordinal))
                {
                    matches.Add(token);
                }
            }

            if (matches.Count == 0)
            {
                continue;
            }

            var updatedText = ReplaceTokens(read.Text, matches, newName);
            byte[] newBytes;
            try
            {
                newBytes = s_strictUtf8.GetBytes(updatedText);
            }
            catch (EncoderFallbackException ex)
            {
                throw new WorkspaceException(
                    ErrorCodes.InvalidArgument,
                    $"文件 {file.RelativePath} 重命名结果无法编码为 UTF-8。",
                    ex);
            }

            var newSha = ComputeSha256(newBytes);
            var diff = BuildUnifiedDiff(file.RelativePath, read.Text, updatedText);

            candidates.Add(new RenameCandidate(
                file.AbsolutePath,
                file.RelativePath,
                matches.Count,
                read.Sha256,
                newSha,
                newBytes,
                diff));
            totalReplacements += matches.Count;
        }

        if (expectedMap is not null)
        {
            foreach (var pair in expectedMap)
            {
                if (seenExpectedKeys.Contains(pair.Key))
                {
                    continue;
                }

                string absPath;
                try
                {
                    absPath = PathPolicy.ResolveRelativePath(projectRoot, pair.Key);
                }
                catch (PathPolicyException ex)
                {
                    throw new WorkspaceException(ErrorCodes.InvalidArgument, ex.Message, ex);
                }

                if (!File.Exists(absPath))
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"expectedFileSha256s 指定的目标文件不存在：{pair.Key}");
                }

                var checkRead = await TryReadSafeUtf8Async(projectRoot, absPath, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(checkRead.Sha256, pair.Value, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"文件 {pair.Key} 的 SHA-256 与预期不一致。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["relativePath"] = pair.Key,
                            ["expectedSha256"] = pair.Value,
                            ["actualSha256"] = checkRead.Sha256
                        });
                }
            }
        }

        if (!request.DryRun && candidates.Count > 0)
        {
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var fileLock = await KeyedFileLock.AcquireAsync(candidate.AbsolutePath, cancellationToken)
                    .ConfigureAwait(false);

                try
                {
                    PathPolicy.EnsureNoReparsePoint(projectRoot, candidate.AbsolutePath);
                }
                catch (PathPolicyException ex)
                {
                    throw new WorkspaceException(ErrorCodes.InvalidArgument, ex.Message, ex);
                }

                if (!File.Exists(candidate.AbsolutePath))
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"写入前目标文件已消失：{candidate.RelativePath}");
                }

                var currentRead = await TryReadSafeUtf8Async(projectRoot, candidate.AbsolutePath, cancellationToken)
                    .ConfigureAwait(false);
                if (!currentRead.Success ||
                    !string.Equals(currentRead.Sha256, candidate.PreviousSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceException(
                        ErrorCodes.PreconditionFailed,
                        $"文件 {candidate.RelativePath} 在写入前已被外部修改。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["relativePath"] = candidate.RelativePath,
                            ["expectedSha256"] = candidate.PreviousSha256,
                            ["actualSha256"] = currentRead.Sha256
                        });
                }

                await AtomicFile.WriteAsync(candidate.AbsolutePath, candidate.NewBytes, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var fileDiffs = candidates.Select(c => new WorkspaceRenameFileDiff
        {
            RelativePath = c.RelativePath,
            Replacements = c.Replacements,
            PreviousSha256 = c.PreviousSha256,
            NewSha256 = c.NewSha256,
            UnifiedDiff = c.UnifiedDiff
        }).ToList();

        var changed = fileDiffs.Count > 0;
        var message = request.DryRun
            ? (changed
                ? $"dry-run：将在 {fileDiffs.Count} 个文件中把 {oldName} 重命名为 {newName}（共 {totalReplacements} 处替换）。"
                : $"dry-run：未找到需要重命名的符号 {oldName}。")
            : (changed
                ? $"已在 {fileDiffs.Count} 个文件中把 {oldName} 重命名为 {newName}（共 {totalReplacements} 处替换）。"
                : $"未找到需要重命名的符号 {oldName}，未修改任何文件。");

        return new WorkspaceRenameSymbolData
        {
            OldName = oldName,
            NewName = newName,
            DryRun = request.DryRun,
            FilesChanged = fileDiffs.Count,
            TotalReplacements = totalReplacements,
            Changed = changed,
            FileDiffs = fileDiffs,
            Message = message
        };
    }

    private static string ResolveExistingProjectRoot(string projectPath)
    {
        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        }
        catch (PathPolicyException ex)
        {
            throw new WorkspaceException(ErrorCodes.InvalidArgument, ex.Message, ex);
        }

        if (!Directory.Exists(projectRoot))
        {
            throw new WorkspaceException(
                ErrorCodes.ProjectNotFound,
                $"项目目录不存在：{projectRoot}");
        }

        return projectRoot;
    }

    private static void ValidateIdentifier(string identifier, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !s_identifierRegex.IsMatch(identifier))
        {
            throw new WorkspaceException(
                ErrorCodes.InvalidArgument,
                $"字段 {fieldName} 必须是合法的 C# 标识符（^[A-Za-z_][A-Za-z0-9_]*$）。");
        }
    }

    private static Dictionary<string, string>? NormalizeExpectedShaMap(Dictionary<string, string>? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var comparer = PathPolicy.PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var normalized = new Dictionary<string, string>(comparer);

        foreach (var pair in raw)
        {
            if (string.IsNullOrWhiteSpace(pair.Value))
            {
                throw new WorkspaceException(
                    ErrorCodes.InvalidArgument,
                    $"expectedFileSha256s 中路径 {pair.Key} 的 SHA-256 不能为空。");
            }

            string rel;
            try
            {
                rel = PathPolicy.NormalizeRelativePath(pair.Key);
            }
            catch (PathPolicyException ex)
            {
                throw new WorkspaceException(ErrorCodes.InvalidArgument, ex.Message, ex);
            }

            normalized[rel] = pair.Value.Trim();
        }

        return normalized;
    }

    private static List<WalkedCSharpFile> WalkCSharpFiles(
        string projectRoot,
        GlobMatcher glob,
        CancellationToken cancellationToken)
    {
        var files = new List<WalkedCSharpFile>();
        WalkDirectory(projectRoot, string.Empty, glob, files, cancellationToken);
        files.Sort((a, b) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
        });
        return files;
    }

    private static void WalkDirectory(
        string currentDir,
        string relativePrefix,
        GlobMatcher glob,
        List<WalkedCSharpFile> files,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        List<string> filePaths;
        try
        {
            filePaths = new List<string>(Directory.EnumerateFiles(currentDir, "*", s_enumerationOptions));
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        foreach (var filePath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(filePath);
            if (!string.Equals(Path.GetExtension(name), ".cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (PathPolicy.IsReparsePoint(filePath))
            {
                continue;
            }

            var rel = relativePrefix.Length == 0 ? name : relativePrefix + "/" + name;
            if (!glob.IsMatch(rel))
            {
                continue;
            }

            files.Add(new WalkedCSharpFile(filePath, rel));
        }

        List<string> dirPaths;
        try
        {
            dirPaths = new List<string>(Directory.EnumerateDirectories(currentDir, "*", s_enumerationOptions));
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        foreach (var dirPath in dirPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dirName = Path.GetFileName(dirPath);
            if (s_excludedDirectories.Contains(dirName))
            {
                continue;
            }

            if (PathPolicy.IsReparsePoint(dirPath))
            {
                continue;
            }

            var rel = relativePrefix.Length == 0 ? dirName : relativePrefix + "/" + dirName;
            WalkDirectory(dirPath, rel, glob, files, cancellationToken);
        }
    }

    private static async Task<SafeFileRead> TryReadSafeUtf8Async(
        string projectRoot,
        string absolutePath,
        CancellationToken cancellationToken)
    {
        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, absolutePath);
        }
        catch (PathPolicyException)
        {
            return SafeFileRead.Failed(exists: true, tooLarge: false);
        }

        byte[] rawBytes;
        try
        {
            await using var stream = new FileStream(
                absolutePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (PathPolicy.IsReparsePoint(absolutePath))
            {
                return SafeFileRead.Failed(exists: true, tooLarge: false);
            }

            if (stream.Length > MaxFileBytes)
            {
                return SafeFileRead.Failed(exists: true, tooLarge: true);
            }

            var capacity = (int)Math.Min(stream.Length, MaxFileBytes);
            using var buffer = new MemoryStream(capacity);
            var chunk = new byte[81920];
            long total = 0;

            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxFileBytes)
                {
                    return SafeFileRead.Failed(exists: true, tooLarge: true);
                }

                buffer.Write(chunk, 0, read);
            }

            rawBytes = buffer.ToArray();
        }
        catch (FileNotFoundException)
        {
            return SafeFileRead.Failed(exists: false, tooLarge: false);
        }
        catch (DirectoryNotFoundException)
        {
            return SafeFileRead.Failed(exists: false, tooLarge: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new WorkspaceException(ErrorCodes.ExecutionFailed, $"没有权限读取文件：{absolutePath}", ex);
        }
        catch (IOException ex)
        {
            throw new WorkspaceException(ErrorCodes.ExecutionFailed, $"读取文件失败：{absolutePath}", ex);
        }

        var sha256 = ComputeSha256(rawBytes);
        var contentSpan = rawBytes.AsSpan();
        if (contentSpan.Length >= 3 && contentSpan[0] == 0xEF && contentSpan[1] == 0xBB && contentSpan[2] == 0xBF)
        {
            contentSpan = contentSpan[3..];
        }

        string text;
        try
        {
            text = s_strictUtf8.GetString(contentSpan);
        }
        catch (DecoderFallbackException)
        {
            return new SafeFileRead(Success: false, Exists: true, TooLarge: false, string.Empty, sha256);
        }

        if (text.IndexOf('\0') >= 0)
        {
            return new SafeFileRead(Success: false, Exists: true, TooLarge: false, string.Empty, sha256);
        }

        return new SafeFileRead(Success: true, Exists: true, TooLarge: false, text, sha256);
    }

    private static string ComputeSha256(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].EndsWith('\r'))
            {
                lines[i] = lines[i][..^1];
            }
        }

        return lines;
    }

    private static bool IsMemberOfType(WorkspaceSymbolDefinition def, string query)
    {
        if (string.IsNullOrEmpty(def.ContainingType))
        {
            return false;
        }

        if (string.Equals(def.ContainingType, query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dotIndex = def.ContainingType.LastIndexOf('.');
        if (dotIndex >= 0)
        {
            var simple = def.ContainingType[(dotIndex + 1)..];
            if (string.Equals(simple, query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ReplaceTokens(string source, List<CsToken> matches, string replacement)
    {
        var sb = new StringBuilder(source.Length);
        var cursor = 0;
        foreach (var match in matches)
        {
            if (match.StartOffset > cursor)
            {
                sb.Append(source, cursor, match.StartOffset - cursor);
            }

            sb.Append(replacement);
            cursor = match.StartOffset + match.Length;
        }

        if (cursor < source.Length)
        {
            sb.Append(source, cursor, source.Length - cursor);
        }

        return sb.ToString();
    }

    private static string BuildUnifiedDiff(string relativePath, string beforeText, string afterText)
    {
        var beforeLines = beforeText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var afterLines = afterText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (beforeLines.SequenceEqual(afterLines, StringComparer.Ordinal))
        {
            return string.Empty;
        }

        var prefix = 0;
        while (prefix < beforeLines.Length && prefix < afterLines.Length &&
               string.Equals(beforeLines[prefix], afterLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < beforeLines.Length - prefix &&
               suffix < afterLines.Length - prefix &&
               string.Equals(
                   beforeLines[beforeLines.Length - 1 - suffix],
                   afterLines[afterLines.Length - 1 - suffix],
                   StringComparison.Ordinal))
        {
            suffix++;
        }

        var ctxStart = Math.Max(0, prefix - 2);
        var beforeEnd = Math.Min(beforeLines.Length, beforeLines.Length - suffix + 2);
        var afterEnd = Math.Min(afterLines.Length, afterLines.Length - suffix + 2);

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(relativePath).Append('\n');
        sb.Append("+++ b/").Append(relativePath).Append('\n');
        sb.Append(
            CultureInfo.InvariantCulture,
            $"@@ -{ctxStart + 1},{beforeEnd - ctxStart} +{ctxStart + 1},{afterEnd - ctxStart} @@\n");

        for (var i = ctxStart; i < prefix; i++)
        {
            sb.Append(' ').Append(beforeLines[i]).Append('\n');
        }

        for (var i = prefix; i < beforeLines.Length - suffix; i++)
        {
            sb.Append('-').Append(beforeLines[i]).Append('\n');
        }

        for (var i = prefix; i < afterLines.Length - suffix; i++)
        {
            sb.Append('+').Append(afterLines[i]).Append('\n');
        }

        for (var i = beforeLines.Length - suffix; i < beforeEnd; i++)
        {
            sb.Append(' ').Append(beforeLines[i]).Append('\n');
        }

        return sb.ToString();
    }

    private readonly record struct WalkedCSharpFile(string AbsolutePath, string RelativePath);

    private readonly record struct SafeFileRead(
        bool Success,
        bool Exists,
        bool TooLarge,
        string Text,
        string Sha256)
    {
        public static SafeFileRead Failed(bool exists, bool tooLarge) =>
            new(false, exists, tooLarge, string.Empty, string.Empty);
    }

    private sealed record RenameCandidate(
        string AbsolutePath,
        string RelativePath,
        int Replacements,
        string PreviousSha256,
        string NewSha256,
        byte[] NewBytes,
        string UnifiedDiff);

    private enum CsTokenKind
    {
        Identifier,
        Number,
        Punctuation
    }

    private readonly record struct CsToken(
        CsTokenKind Kind,
        string Text,
        int StartOffset,
        int Length,
        int LineNumber,
        int Column,
        bool IsVerbatim)
    {
        public bool Is(string punctuation) =>
            Kind == CsTokenKind.Punctuation && string.Equals(Text, punctuation, StringComparison.Ordinal);

        public bool IsKeyword(string keyword) =>
            Kind == CsTokenKind.Identifier && !IsVerbatim && string.Equals(Text, keyword, StringComparison.Ordinal);
    }

    private static class CSharpLexer
    {
        public static List<CsToken> Tokenize(string source)
        {
            var tokens = new List<CsToken>();
            var len = source.Length;
            var i = 0;
            var line = 1;
            var lineStart = 0;

            while (i < len)
            {
                var c = source[i];

                // 空白字符（含换行跟踪）
                if (c == '\n')
                {
                    line++;
                    i++;
                    lineStart = i;
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                // 单行注释 //
                if (c == '/' && i + 1 < len && source[i + 1] == '/')
                {
                    i += 2;
                    while (i < len && source[i] != '\n')
                    {
                        i++;
                    }
                    continue;
                }

                // 块注释 /* ... */
                if (c == '/' && i + 1 < len && source[i + 1] == '*')
                {
                    i += 2;
                    while (i < len)
                    {
                        if (source[i] == '\n')
                        {
                            line++;
                            i++;
                            lineStart = i;
                        }
                        else if (source[i] == '*' && i + 1 < len && source[i + 1] == '/')
                        {
                            i += 2;
                            break;
                        }
                        else
                        {
                            i++;
                        }
                    }
                    continue;
                }

                // 原生字符串字面量 """...""" 或 $"""...""" / $$"""..."""
                if (TryGetRawStringQuoteStart(source, i, out var rawQuoteStart, out var quoteCount))
                {
                    i = rawQuoteStart + quoteCount;
                    while (i < len)
                    {
                        if (source[i] == '\n')
                        {
                            line++;
                            i++;
                            lineStart = i;
                        }
                        else if (source[i] == '"')
                        {
                            var run = 0;
                            while (i + run < len && source[i + run] == '"')
                            {
                                run++;
                            }

                            if (run >= quoteCount)
                            {
                                i += quoteCount;
                                break;
                            }

                            i += run;
                        }
                        else
                        {
                            i++;
                        }
                    }
                    continue;
                }

                // 逐字字符串字面量 @"..." / @$"..." / $@"..."
                if (TryGetVerbatimStringBodyStart(source, i, out var verbatimBodyStart))
                {
                    i = verbatimBodyStart;
                    while (i < len)
                    {
                        if (source[i] == '\n')
                        {
                            line++;
                            i++;
                            lineStart = i;
                        }
                        else if (source[i] == '"')
                        {
                            if (i + 1 < len && source[i + 1] == '"')
                            {
                                i += 2;
                            }
                            else
                            {
                                i++;
                                break;
                            }
                        }
                        else
                        {
                            i++;
                        }
                    }
                    continue;
                }

                // 普通或插值字符串字面量 "..." / $"..."
                if (c == '"' || (c == '$' && i + 1 < len && source[i + 1] == '"'))
                {
                    i += c == '$' ? 2 : 1;
                    while (i < len)
                    {
                        if (source[i] == '\\' && i + 1 < len)
                        {
                            if (source[i + 1] == '\n')
                            {
                                line++;
                                i += 2;
                                lineStart = i;
                            }
                            else
                            {
                                i += 2;
                            }
                        }
                        else if (source[i] == '"')
                        {
                            i++;
                            break;
                        }
                        else if (source[i] == '\n')
                        {
                            line++;
                            i++;
                            lineStart = i;
                            break;
                        }
                        else
                        {
                            i++;
                        }
                    }
                    continue;
                }

                // 字符字面量 '...'
                if (c == '\'')
                {
                    i++;
                    while (i < len)
                    {
                        if (source[i] == '\\' && i + 1 < len)
                        {
                            if (source[i + 1] == '\n')
                            {
                                line++;
                                i += 2;
                                lineStart = i;
                            }
                            else
                            {
                                i += 2;
                            }
                        }
                        else if (source[i] == '\'')
                        {
                            i++;
                            break;
                        }
                        else if (source[i] == '\n')
                        {
                            line++;
                            i++;
                            lineStart = i;
                            break;
                        }
                        else
                        {
                            i++;
                        }
                    }
                    continue;
                }

                // @逐字标识符
                if (c == '@' && i + 1 < len && IsIdentifierStart(source[i + 1]))
                {
                    var start = i;
                    var col = i - lineStart + 1;
                    i += 2;
                    while (i < len && IsIdentifierPart(source[i]))
                    {
                        i++;
                    }

                    tokens.Add(new CsToken(
                        CsTokenKind.Identifier,
                        source.Substring(start + 1, i - start - 1),
                        start,
                        i - start,
                        line,
                        col,
                        IsVerbatim: true));
                    continue;
                }

                // 普通标识符 / 关键字
                if (IsIdentifierStart(c))
                {
                    var start = i;
                    var col = i - lineStart + 1;
                    i++;
                    while (i < len && IsIdentifierPart(source[i]))
                    {
                        i++;
                    }

                    tokens.Add(new CsToken(
                        CsTokenKind.Identifier,
                        source.Substring(start, i - start),
                        start,
                        i - start,
                        line,
                        col,
                        IsVerbatim: false));
                    continue;
                }

                // 数字字面量
                if (char.IsDigit(c) || (c == '.' && i + 1 < len && char.IsDigit(source[i + 1])))
                {
                    var start = i;
                    var col = i - lineStart + 1;
                    if (c == '.')
                    {
                        i++;
                    }

                    while (i < len)
                    {
                        var ch = source[i];
                        if (char.IsLetterOrDigit(ch) || ch == '_')
                        {
                            if ((ch == 'e' || ch == 'E') && i + 1 < len && (source[i + 1] == '+' || source[i + 1] == '-'))
                            {
                                i += 2;
                                continue;
                            }
                            i++;
                        }
                        else if (ch == '.' && i + 1 < len && char.IsDigit(source[i + 1]))
                        {
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    tokens.Add(new CsToken(
                        CsTokenKind.Number,
                        source.Substring(start, i - start),
                        start,
                        i - start,
                        line,
                        col,
                        IsVerbatim: false));
                    continue;
                }

                // 双字符符号 =>
                if (c == '=' && i + 1 < len && source[i + 1] == '>')
                {
                    tokens.Add(new CsToken(
                        CsTokenKind.Punctuation,
                        "=>",
                        i,
                        2,
                        line,
                        i - lineStart + 1,
                        IsVerbatim: false));
                    i += 2;
                    continue;
                }

                // 单字符符号
                tokens.Add(new CsToken(
                    CsTokenKind.Punctuation,
                    source.Substring(i, 1),
                    i,
                    1,
                    line,
                    i - lineStart + 1,
                    IsVerbatim: false));
                i++;
            }

            return tokens;
        }

        private static bool TryGetRawStringQuoteStart(string source, int index, out int quoteStart, out int quoteCount)
        {
            var pos = index;
            while (pos < source.Length && source[pos] == '$')
            {
                pos++;
            }

            if (pos + 2 < source.Length &&
                source[pos] == '"' &&
                source[pos + 1] == '"' &&
                source[pos + 2] == '"')
            {
                quoteStart = pos;
                quoteCount = 0;
                while (pos + quoteCount < source.Length && source[pos + quoteCount] == '"')
                {
                    quoteCount++;
                }

                return true;
            }

            quoteStart = 0;
            quoteCount = 0;
            return false;
        }

        private static bool TryGetVerbatimStringBodyStart(string source, int index, out int bodyStart)
        {
            var len = source.Length;
            if (source[index] == '@')
            {
                if (index + 1 < len && source[index + 1] == '"')
                {
                    bodyStart = index + 2;
                    return true;
                }

                if (index + 2 < len && source[index + 1] == '$' && source[index + 2] == '"')
                {
                    bodyStart = index + 3;
                    return true;
                }
            }
            else if (source[index] == '$' && index + 2 < len && source[index + 1] == '@' && source[index + 2] == '"')
            {
                bodyStart = index + 3;
                return true;
            }

            bodyStart = 0;
            return false;
        }

        private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

        private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    private enum ScopeKind
    {
        Namespace,
        Type,
        Enum
    }

    private sealed record ScopeFrame(ScopeKind Kind, string Name, int OpenDepth, bool IsFileScoped);

    private static class CSharpDeclarationParser
    {
        public static List<WorkspaceSymbolDefinition> ExtractDeclarations(
            string source,
            string relativePath,
            List<CsToken> tokens)
        {
            var results = new List<WorkspaceSymbolDefinition>();
            var scopes = new List<ScopeFrame>();
            var braceDepth = 0;
            var i = 0;

            while (i < tokens.Count)
            {
                var tok = tokens[i];

                if (tok.Is("{"))
                {
                    braceDepth++;
                    i++;
                    continue;
                }

                if (tok.Is("}"))
                {
                    for (var s = scopes.Count - 1; s >= 0; s--)
                    {
                        if (!scopes[s].IsFileScoped && scopes[s].OpenDepth == braceDepth)
                        {
                            scopes.RemoveAt(s);
                        }
                    }

                    braceDepth = Math.Max(0, braceDepth - 1);
                    i++;
                    continue;
                }

                if (tok.Is(";"))
                {
                    i++;
                    continue;
                }

                // 枚举成员解析
                if (scopes.Count > 0 && scopes[^1].Kind == ScopeKind.Enum)
                {
                    if (tok.Kind == CsTokenKind.Identifier && !IsAttributeStart(tokens, i))
                    {
                        var enumName = GetCurrentContainingType(scopes);
                        var ns = GetCurrentNamespace(scopes);
                        var sigEnd = tok.StartOffset + tok.Length;
                        results.Add(new WorkspaceSymbolDefinition
                        {
                            Name = tok.Text,
                            Kind = "field",
                            ContainingType = enumName,
                            Namespace = ns,
                            RelativePath = relativePath,
                            LineNumber = tok.LineNumber,
                            Signature = tok.Text
                        });
                    }

                    i++;
                    while (i < tokens.Count && !tokens[i].Is(",") && !tokens[i].Is("}"))
                    {
                        if (tokens[i].Is("["))
                        {
                            i = SkipBalanced(tokens, i, "[", "]");
                        }
                        else
                        {
                            i++;
                        }
                    }

                    if (i < tokens.Count && tokens[i].Is(","))
                    {
                        i++;
                    }
                    continue;
                }

                // 跳过前置特性 [Attr(...)]
                while (i < tokens.Count && tokens[i].Is("["))
                {
                    i = SkipBalanced(tokens, i, "[", "]");
                }

                if (i >= tokens.Count || tokens[i].Is("}") || tokens[i].Is(";"))
                {
                    continue;
                }

                // 跳过顶层 using / global using / extern 指令
                var currentContainingType = GetCurrentContainingType(scopes);
                if (string.IsNullOrEmpty(currentContainingType) &&
                    (tokens[i].IsKeyword("using") ||
                     (tokens[i].IsKeyword("global") && i + 1 < tokens.Count && tokens[i + 1].IsKeyword("using")) ||
                     tokens[i].IsKeyword("extern")))
                {
                    i = SkipToSemicolon(tokens, i);
                    continue;
                }

                // 收集声明头直至顶层 {、;、= 或 =>
                var headerStart = i;
                var terminatorIdx = FindHeaderTerminator(tokens, headerStart);
                if (terminatorIdx < headerStart)
                {
                    break;
                }

                var terminator = tokens[terminatorIdx];
                var headerEnd = terminatorIdx; // 不含终结符
                var currentNs = GetCurrentNamespace(scopes);

                // 1. namespace 声明
                var nsIdx = FindKeywordBefore(tokens, headerStart, headerEnd, "namespace");
                if (nsIdx >= 0)
                {
                    var nsName = ReadQualifiedName(tokens, nsIdx + 1, headerEnd);
                    if (!string.IsNullOrEmpty(nsName))
                    {
                        results.Add(new WorkspaceSymbolDefinition
                        {
                            Name = nsName,
                            Kind = "namespace",
                            ContainingType = string.Empty,
                            Namespace = currentNs,
                            RelativePath = relativePath,
                            LineNumber = tokens[nsIdx].LineNumber,
                            Signature = BuildSignature(source, tokens[headerStart].StartOffset, terminator.StartOffset)
                        });

                        if (terminator.Is("{"))
                        {
                            braceDepth++;
                            scopes.Add(new ScopeFrame(ScopeKind.Namespace, nsName, braceDepth, IsFileScoped: false));
                            i = terminatorIdx + 1;
                        }
                        else if (terminator.Is(";"))
                        {
                            scopes.Add(new ScopeFrame(ScopeKind.Namespace, nsName, OpenDepth: -1, IsFileScoped: true));
                            i = terminatorIdx + 1;
                        }
                        else
                        {
                            i = AdvanceAfterStatement(tokens, terminatorIdx);
                        }
                        continue;
                    }
                }

                // 2. delegate 跳过
                if (FindKeywordInHeaderPrefix(tokens, headerStart, headerEnd, "delegate") >= 0)
                {
                    i = SkipToSemicolon(tokens, terminatorIdx);
                    continue;
                }

                // 3. 类型声明：class / struct / interface / record / enum
                if (TryFindTypeDeclaration(tokens, headerStart, headerEnd, out var typeKind, out var typeNameTok))
                {
                    results.Add(new WorkspaceSymbolDefinition
                    {
                        Name = typeNameTok.Text,
                        Kind = typeKind,
                        ContainingType = currentContainingType,
                        Namespace = currentNs,
                        RelativePath = relativePath,
                        LineNumber = typeNameTok.LineNumber,
                        Signature = BuildSignature(source, tokens[headerStart].StartOffset, terminator.StartOffset)
                    });

                    if (terminator.Is("{"))
                    {
                        braceDepth++;
                        var scopeKind = typeKind == "enum" ? ScopeKind.Enum : ScopeKind.Type;
                        scopes.Add(new ScopeFrame(scopeKind, typeNameTok.Text, braceDepth, IsFileScoped: false));
                        i = terminatorIdx + 1;
                    }
                    else
                    {
                        i = AdvanceAfterStatement(tokens, terminatorIdx);
                    }
                    continue;
                }

                // 4. 仅在类型作用域内解析成员（event / method / property / field）
                if (!string.IsNullOrEmpty(currentContainingType))
                {
                    // operator 声明跳过
                    if (FindKeywordInHeaderPrefix(tokens, headerStart, headerEnd, "operator") >= 0)
                    {
                        i = AdvanceAfterMember(tokens, terminatorIdx);
                        continue;
                    }

                    // 4a. event 声明
                    if (FindKeywordInHeaderPrefix(tokens, headerStart, headerEnd, "event") >= 0)
                    {
                        var eventName = FindLastIdentifier(tokens, headerStart, headerEnd);
                        if (eventName is { } ev)
                        {
                            results.Add(new WorkspaceSymbolDefinition
                            {
                                Name = ev.Text,
                                Kind = "event",
                                ContainingType = currentContainingType,
                                Namespace = currentNs,
                                RelativePath = relativePath,
                                LineNumber = ev.LineNumber,
                                Signature = BuildSignature(source, tokens[headerStart].StartOffset, terminator.StartOffset)
                            });
                        }

                        i = AdvanceAfterMember(tokens, terminatorIdx);
                        continue;
                    }

                    // 4b. method（含构造函数/析构函数）
                    if (TryFindMethodName(tokens, headerStart, headerEnd, out var methodNameTok))
                    {
                        results.Add(new WorkspaceSymbolDefinition
                        {
                            Name = methodNameTok.Text,
                            Kind = "method",
                            ContainingType = currentContainingType,
                            Namespace = currentNs,
                            RelativePath = relativePath,
                            LineNumber = methodNameTok.LineNumber,
                            Signature = BuildSignature(source, tokens[headerStart].StartOffset, terminator.StartOffset)
                        });

                        i = AdvanceAfterMember(tokens, terminatorIdx);
                        continue;
                    }

                    // 4c. property（以 { 或 => 结束，且无方法参数列表）
                    if (terminator.Is("{") || terminator.Is("=>"))
                    {
                        if (TryFindPropertyName(tokens, headerStart, headerEnd, out var propName, out var propLine))
                        {
                            results.Add(new WorkspaceSymbolDefinition
                            {
                                Name = propName,
                                Kind = "property",
                                ContainingType = currentContainingType,
                                Namespace = currentNs,
                                RelativePath = relativePath,
                                LineNumber = propLine,
                                Signature = BuildSignature(source, tokens[headerStart].StartOffset, terminator.StartOffset)
                            });
                        }

                        i = AdvanceAfterProperty(tokens, terminatorIdx);
                        continue;
                    }

                    // 4d. field（以 = 或 ; 结束，且支持逗号分隔多字段声明）
                    if (terminator.Is("=") || terminator.Is(";"))
                    {
                        var firstField = FindLastIdentifier(tokens, headerStart, headerEnd);
                        if (firstField is { } ff)
                        {
                            results.Add(new WorkspaceSymbolDefinition
                            {
                                Name = ff.Text,
                                Kind = "field",
                                ContainingType = currentContainingType,
                                Namespace = currentNs,
                                RelativePath = relativePath,
                                LineNumber = ff.LineNumber,
                                Signature = BuildSignature(source, tokens[headerStart].StartOffset, terminator.StartOffset)
                            });
                        }

                        if (terminator.Is("="))
                        {
                            i = ConsumeExtraFieldDeclaratorsAndEnd(
                                source,
                                relativePath,
                                tokens,
                                terminatorIdx,
                                currentContainingType,
                                currentNs,
                                results);
                        }
                        else
                        {
                            i = terminatorIdx + 1;
                        }
                        continue;
                    }
                }

                // 顶层语句或未知结构：安全前进
                i = AdvanceAfterMember(tokens, terminatorIdx);
            }

            return results;
        }

        private static bool IsAttributeStart(List<CsToken> tokens, int idx) =>
            idx > 0 && tokens[idx - 1].Is("[");

        private static string GetCurrentNamespace(List<ScopeFrame> scopes)
        {
            if (scopes.Count == 0)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            foreach (var scope in scopes)
            {
                if (scope.Kind == ScopeKind.Namespace && !string.IsNullOrEmpty(scope.Name))
                {
                    parts.Add(scope.Name);
                }
            }

            return parts.Count == 0 ? string.Empty : string.Join(".", parts);
        }

        private static string GetCurrentContainingType(List<ScopeFrame> scopes)
        {
            if (scopes.Count == 0)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            foreach (var scope in scopes)
            {
                if (scope.Kind is ScopeKind.Type or ScopeKind.Enum && !string.IsNullOrEmpty(scope.Name))
                {
                    parts.Add(scope.Name);
                }
            }

            return parts.Count == 0 ? string.Empty : string.Join(".", parts);
        }

        private static int FindHeaderTerminator(List<CsToken> tokens, int start)
        {
            var paren = 0;
            var bracket = 0;

            for (var i = start; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.Is("("))
                {
                    paren++;
                }
                else if (tok.Is(")"))
                {
                    if (paren > 0) paren--;
                }
                else if (tok.Is("["))
                {
                    bracket++;
                }
                else if (tok.Is("]"))
                {
                    if (bracket > 0) bracket--;
                }
                else if (paren == 0 && bracket == 0)
                {
                    if (tok.Is("{") || tok.Is(";") || tok.Is("=") || tok.Is("=>"))
                    {
                        return i;
                    }

                    if (tok.Is("}"))
                    {
                        return i > start ? i - 1 : i;
                    }
                }
            }

            return tokens.Count - 1;
        }

        private static int FindKeywordBefore(List<CsToken> tokens, int start, int end, string keyword)
        {
            var paren = 0;
            for (var i = start; i < end; i++)
            {
                if (tokens[i].Is("(")) paren++;
                else if (tokens[i].Is(")") && paren > 0) paren--;
                else if (paren == 0 && tokens[i].IsKeyword(keyword))
                {
                    return i;
                }
            }
            return -1;
        }

        private static int FindKeywordInHeaderPrefix(List<CsToken> tokens, int start, int end, string keyword)
        {
            for (var i = start; i < end; i++)
            {
                var tok = tokens[i];
                if (tok.Is("(") || tok.Is(":") || tok.IsKeyword("where"))
                {
                    break;
                }

                if (tok.IsKeyword(keyword))
                {
                    return i;
                }
            }
            return -1;
        }

        private static string ReadQualifiedName(List<CsToken> tokens, int start, int end)
        {
            var sb = new StringBuilder();
            for (var i = start; i < end; i++)
            {
                if (tokens[i].Kind == CsTokenKind.Identifier || tokens[i].Is("."))
                {
                    sb.Append(tokens[i].Text);
                }
                else
                {
                    break;
                }
            }
            return sb.ToString();
        }

        private static bool TryFindTypeDeclaration(
            List<CsToken> tokens,
            int start,
            int end,
            out string typeKind,
            out CsToken nameToken)
        {
            for (var i = start; i < end; i++)
            {
                var tok = tokens[i];
                if (tok.Is("(") || tok.Is(":") || tok.IsKeyword("where"))
                {
                    break;
                }

                if (tok.Kind == CsTokenKind.Identifier && !tok.IsVerbatim && s_typeKeywords.Contains(tok.Text))
                {
                    typeKind = tok.Text;
                    var nameIdx = i + 1;
                    if (typeKind == "record" &&
                        nameIdx < end &&
                        (tokens[nameIdx].IsKeyword("class") || tokens[nameIdx].IsKeyword("struct")))
                    {
                        nameIdx++;
                    }

                    if (nameIdx < end && tokens[nameIdx].Kind == CsTokenKind.Identifier)
                    {
                        nameToken = tokens[nameIdx];
                        return true;
                    }

                    break;
                }
            }

            typeKind = string.Empty;
            nameToken = default;
            return false;
        }

        private static bool TryFindMethodName(
            List<CsToken> tokens,
            int start,
            int end,
            out CsToken nameToken)
        {
            var i = start;
            while (i < end)
            {
                var tok = tokens[i];
                if (tok.Is(":") || tok.IsKeyword("where"))
                {
                    break;
                }

                if (tok.Is("("))
                {
                    var closeIdx = FindMatchingClose(tokens, i, end, "(", ")");
                    if (closeIdx < 0)
                    {
                        break;
                    }

                    // 判断 ( 前面是否有合法方法名（可能隔着 <...> 泛型参数）
                    var nameIdx = i - 1;
                    if (nameIdx >= start && tokens[nameIdx].Is(">"))
                    {
                        nameIdx = FindMatchingAngleOpen(tokens, start, nameIdx) - 1;
                    }

                    // 如果 ) 后面紧跟非关键字标识符（例如元组返回类型 `(int a, int b) Prop`），则这不是方法参数列表
                    var afterClose = closeIdx + 1;
                    var followedByMemberName = afterClose < end &&
                                               tokens[afterClose].Kind == CsTokenKind.Identifier &&
                                               !tokens[afterClose].IsKeyword("where");

                    if (!followedByMemberName &&
                        nameIdx >= start &&
                        tokens[nameIdx].Kind == CsTokenKind.Identifier &&
                        (tokens[nameIdx].IsVerbatim || !s_modifierKeywords.Contains(tokens[nameIdx].Text)))
                    {
                        nameToken = tokens[nameIdx];
                        return true;
                    }

                    i = closeIdx + 1;
                    continue;
                }

                i++;
            }

            nameToken = default;
            return false;
        }

        private static bool TryFindPropertyName(
            List<CsToken> tokens,
            int start,
            int end,
            out string name,
            out int lineNumber)
        {
            if (end > start && tokens[end - 1].Is("]"))
            {
                var openBracket = FindMatchingBracketOpen(tokens, start, end - 1);
                if (openBracket > start && tokens[openBracket - 1].IsKeyword("this"))
                {
                    name = "this[]";
                    lineNumber = tokens[openBracket - 1].LineNumber;
                    return true;
                }
            }

            var ident = FindLastIdentifier(tokens, start, end);
            if (ident is { } found)
            {
                name = found.Text;
                lineNumber = found.LineNumber;
                return true;
            }

            name = string.Empty;
            lineNumber = 0;
            return false;
        }

        private static CsToken? FindLastIdentifier(List<CsToken> tokens, int start, int end)
        {
            for (var i = end - 1; i >= start; i--)
            {
                if (tokens[i].Kind == CsTokenKind.Identifier)
                {
                    return tokens[i];
                }
            }
            return null;
        }

        private static int FindMatchingClose(List<CsToken> tokens, int openIdx, int limit, string open, string close)
        {
            var depth = 0;
            for (var i = openIdx; i < limit; i++)
            {
                if (tokens[i].Is(open)) depth++;
                else if (tokens[i].Is(close))
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static int FindMatchingAngleOpen(List<CsToken> tokens, int start, int closeIdx)
        {
            var depth = 0;
            for (var i = closeIdx; i >= start; i--)
            {
                if (tokens[i].Is(">")) depth++;
                else if (tokens[i].Is("<"))
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static int FindMatchingBracketOpen(List<CsToken> tokens, int start, int closeIdx)
        {
            var depth = 0;
            for (var i = closeIdx; i >= start; i--)
            {
                if (tokens[i].Is("]")) depth++;
                else if (tokens[i].Is("["))
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static int SkipBalanced(List<CsToken> tokens, int start, string open, string close)
        {
            var depth = 0;
            var i = start;
            while (i < tokens.Count)
            {
                if (tokens[i].Is(open)) depth++;
                else if (tokens[i].Is(close))
                {
                    depth--;
                    if (depth <= 0) return i + 1;
                }
                i++;
            }
            return tokens.Count;
        }

        private static int SkipToSemicolon(List<CsToken> tokens, int start)
        {
            var brace = 0;
            var paren = 0;
            var bracket = 0;
            var i = start;
            while (i < tokens.Count)
            {
                var tok = tokens[i];
                if (tok.Is("{")) brace++;
                else if (tok.Is("}"))
                {
                    if (brace == 0) return i;
                    brace--;
                }
                else if (tok.Is("(")) paren++;
                else if (tok.Is(")") && paren > 0) paren--;
                else if (tok.Is("[")) bracket++;
                else if (tok.Is("]") && bracket > 0) bracket--;
                else if (tok.Is(";") && brace == 0 && paren == 0 && bracket == 0)
                {
                    return i + 1;
                }

                i++;
            }
            return tokens.Count;
        }

        private static int AdvanceAfterStatement(List<CsToken> tokens, int terminatorIdx)
        {
            if (tokens[terminatorIdx].Is("{"))
            {
                return SkipBalanced(tokens, terminatorIdx, "{", "}");
            }

            return SkipToSemicolon(tokens, terminatorIdx);
        }

        private static int AdvanceAfterMember(List<CsToken> tokens, int terminatorIdx)
        {
            if (tokens[terminatorIdx].Is("{"))
            {
                return SkipBalanced(tokens, terminatorIdx, "{", "}");
            }

            if (tokens[terminatorIdx].Is(";"))
            {
                return terminatorIdx + 1;
            }

            return SkipToSemicolon(tokens, terminatorIdx);
        }

        private static int AdvanceAfterProperty(List<CsToken> tokens, int terminatorIdx)
        {
            if (tokens[terminatorIdx].Is("{"))
            {
                var afterBlock = SkipBalanced(tokens, terminatorIdx, "{", "}");
                if (afterBlock < tokens.Count && tokens[afterBlock].Is("="))
                {
                    return SkipToSemicolon(tokens, afterBlock);
                }

                return afterBlock;
            }

            return SkipToSemicolon(tokens, terminatorIdx);
        }

        private static int ConsumeExtraFieldDeclaratorsAndEnd(
            string source,
            string relativePath,
            List<CsToken> tokens,
            int equalsIdx,
            string containingType,
            string ns,
            List<WorkspaceSymbolDefinition> results)
        {
            var brace = 0;
            var paren = 0;
            var bracket = 0;
            var angle = 0;
            var i = equalsIdx + 1;

            while (i < tokens.Count)
            {
                var tok = tokens[i];
                if (tok.Is("{")) brace++;
                else if (tok.Is("}"))
                {
                    if (brace == 0) return i;
                    brace--;
                }
                else if (tok.Is("(")) paren++;
                else if (tok.Is(")") && paren > 0) paren--;
                else if (tok.Is("[")) bracket++;
                else if (tok.Is("]") && bracket > 0) bracket--;
                else if (tok.Is("<") && paren == 0 && brace == 0) angle++;
                else if (tok.Is(">") && angle > 0) angle--;
                else if (brace == 0 && paren == 0 && bracket == 0 && angle == 0)
                {
                    if (tok.Is(";"))
                    {
                        return i + 1;
                    }

                    if (tok.Is(",") && i + 1 < tokens.Count && tokens[i + 1].Kind == CsTokenKind.Identifier)
                    {
                        var extra = tokens[i + 1];
                        results.Add(new WorkspaceSymbolDefinition
                        {
                            Name = extra.Text,
                            Kind = "field",
                            ContainingType = containingType,
                            Namespace = ns,
                            RelativePath = relativePath,
                            LineNumber = extra.LineNumber,
                            Signature = extra.Text
                        });
                    }
                }

                i++;
            }

            return tokens.Count;
        }

        private static string BuildSignature(string source, int startOffset, int endOffset)
        {
            if (endOffset <= startOffset || startOffset < 0 || endOffset > source.Length)
            {
                return string.Empty;
            }

            var slice = source.AsSpan(startOffset, endOffset - startOffset);
            var sb = new StringBuilder(Math.Min(slice.Length, 200));
            var lastWasSpace = true;

            foreach (var ch in slice)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!lastWasSpace)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    lastWasSpace = false;
                }

                if (sb.Length >= 200)
                {
                    break;
                }
            }

            return sb.ToString().Trim();
        }
    }

    private sealed class GlobMatcher
    {
        private readonly string[] _segments;

        private GlobMatcher(string[] segments)
        {
            _segments = segments;
        }

        public static GlobMatcher Parse(string? pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 不能为空。");
            }

            if (pattern.IndexOf('\0') >= 0)
            {
                throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 不能包含 NUL。");
            }

            if (pattern.IndexOf('\\') >= 0)
            {
                throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 必须使用 / 作为路径分隔符。");
            }

            if (pattern.IndexOf(':') >= 0 || pattern[0] == '/' || Path.IsPathRooted(pattern))
            {
                throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 不能是绝对路径、盘符或 UNC 路径。");
            }

            var segments = pattern.Split('/');
            foreach (var segment in segments)
            {
                if (segment.Length == 0 || segment == "." || segment == "..")
                {
                    throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 包含无效路径段。");
                }

                if (segment.EndsWith(' ') || segment.EndsWith('.'))
                {
                    throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 段不能以空格或点结尾。");
                }

                foreach (var ch in segment)
                {
                    if (ch < 32)
                    {
                        throw new WorkspaceException(ErrorCodes.InvalidArgument, "glob 包含控制字符。");
                    }
                }
            }

            return new GlobMatcher(segments);
        }

        public bool IsMatch(string relativePath)
        {
            var pathSegments = relativePath.Split('/');
            var memo = new sbyte[_segments.Length + 1, pathSegments.Length + 1];
            return MatchSegments(pathSegments, 0, 0, memo);
        }

        private bool MatchSegments(string[] pathSegments, int patternIndex, int pathIndex, sbyte[,] memo)
        {
            if (memo[patternIndex, pathIndex] != 0)
            {
                return memo[patternIndex, pathIndex] == 1;
            }

            bool matched;
            if (patternIndex == _segments.Length)
            {
                matched = pathIndex == pathSegments.Length;
            }
            else if (_segments[patternIndex] == "**")
            {
                matched = MatchSegments(pathSegments, patternIndex + 1, pathIndex, memo) ||
                          (pathIndex < pathSegments.Length && MatchSegments(pathSegments, patternIndex, pathIndex + 1, memo));
            }
            else
            {
                matched = pathIndex < pathSegments.Length &&
                          MatchSingleSegment(_segments[patternIndex], pathSegments[pathIndex]) &&
                          MatchSegments(pathSegments, patternIndex + 1, pathIndex + 1, memo);
            }

            memo[patternIndex, pathIndex] = matched ? (sbyte)1 : (sbyte)-1;
            return matched;
        }

        private static bool MatchSingleSegment(string pattern, string value)
        {
            var patternIndex = 0;
            var valueIndex = 0;
            var starIndex = -1;
            var starValueIndex = -1;

            while (valueIndex < value.Length)
            {
                if (patternIndex < pattern.Length &&
                    (pattern[patternIndex] == '?' || CharsEqual(pattern[patternIndex], value[valueIndex])))
                {
                    patternIndex++;
                    valueIndex++;
                }
                else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
                {
                    starIndex = patternIndex++;
                    starValueIndex = valueIndex;
                }
                else if (starIndex >= 0)
                {
                    patternIndex = starIndex + 1;
                    valueIndex = ++starValueIndex;
                }
                else
                {
                    return false;
                }
            }

            while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                patternIndex++;
            }

            return patternIndex == pattern.Length;
        }

        private static bool CharsEqual(char left, char right) =>
            left == right ||
            (OperatingSystem.IsWindows() && char.ToUpperInvariant(left) == char.ToUpperInvariant(right));
    }
}

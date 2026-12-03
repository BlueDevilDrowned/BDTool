using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BDTool.Tools.P1VerificationRunner;

internal sealed record CompilationEventPrefix(int Count, string Round, string Text);

/// <summary>
/// Validates bounded single-round compilation witness streams (requested -> begin -> end)
/// and verifies that GET /api/editor_status compiling=true landed strictly inside [begin, end).
/// </summary>
internal static class CompilationWindowValidator
{
    private static readonly Regex LinePattern = new(
        @"\A(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}Z)\t([a-f0-9]{32})\t(requested|begin|end)\z",
        RegexOptions.CultureInvariant);

    private static readonly string[] ExpectedOrder = ["requested", "begin", "end"];

    public static CompilationEventPrefix ParseEvents(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new CompilationEventPrefix(0, string.Empty, string.Empty);
        }

        var lines = text.Split('\n');
        if (lines[^1].Length != 0 || lines.Length > 4)
        {
            throw new InvalidDataException("Compilation witness is not a valid bounded prefix.");
        }

        var round = string.Empty;
        var count = 0;
        var previous = DateTimeOffset.MinValue;
        for (var i = 0; i < lines.Length - 1; i++)
        {
            var match = LinePattern.Match(lines[i]);
            if (!match.Success)
            {
                throw new InvalidDataException("Invalid compilation witness line.");
            }

            var timestamp = DateTimeOffset.ParseExact(
                match.Groups[1].Value,
                "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal);
            var lineRound = match.Groups[2].Value;
            var phase = match.Groups[3].Value;
            if (!string.Equals(phase, ExpectedOrder[i], StringComparison.Ordinal) ||
                timestamp < previous ||
                (i > 0 && !string.Equals(lineRound, round, StringComparison.Ordinal)))
            {
                throw new InvalidDataException("Compilation round, sequence, or timestamp mismatch.");
            }

            round = lineRound;
            count++;
            previous = timestamp;
        }

        return new CompilationEventPrefix(count, round, text);
    }

    public static CompilationEventPrefix ReadEvents(string filePath)
    {
        if (!IsolatedEditorGate.TryAssertPlainEvidenceFile(filePath))
        {
            return ParseEvents(string.Empty);
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > 512)
        {
            throw new InvalidDataException("Compilation witness exceeded fixed format size limit.");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return ParseEvents(Encoding.ASCII.GetString(bytes));
    }

    public static bool IsValidWindowSample(
        CompilationEventPrefix before,
        DirectStatusSample sample,
        CompilationEventPrefix after,
        CompilationEventPrefix final)
    {
        return before.Count == 2 &&
               after.Count == 2 &&
               string.Equals(before.Text, after.Text, StringComparison.Ordinal) &&
               final.Count == 3 &&
               final.Text.StartsWith(before.Text, StringComparison.Ordinal) &&
               string.Equals(sample.Kind, "status", StringComparison.Ordinal) &&
               sample.HttpStatus == 200 &&
               sample.Compiling == true;
    }
}

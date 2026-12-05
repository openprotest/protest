using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Protest.Ares;

internal static partial class Core {
    internal const int MAX_FILES = 4;                //text files attached to one message
    internal const int MAX_FILE_LENGTH = 128 * 1024; //characters of each
    private const int MAX_FILE_NAME = 255;

    internal sealed record AttachedFile(string Name, string Text);

    //The text files attached to a message, with their line breaks as \n. Null when they are valid, else the error for the user,
    //empty for a malformed request.
    internal static string ReadFiles(JsonElement root, out AttachedFile[] files) {
        files = [];
        if (!root.TryGetProperty("files", out JsonElement entries) || entries.ValueKind == JsonValueKind.Null) return null;
        if (entries.ValueKind != JsonValueKind.Array) return String.Empty;
        if (entries.GetArrayLength() > MAX_FILES) return $"A message can have up to {MAX_FILES} files.";

        List<AttachedFile> list = new List<AttachedFile>();
        foreach (JsonElement entry in entries.EnumerateArray()) {
            if (entry.ValueKind != JsonValueKind.Object) return String.Empty;

            string name = GetString(entry, "name")?.Trim();
            string text = GetString(entry, "text");
            if (String.IsNullOrEmpty(name) || name.Length > MAX_FILE_NAME || name.Any(Char.IsControl) || text is null) return String.Empty;

            if (text.Length > MAX_FILE_LENGTH) return String.Create(CultureInfo.InvariantCulture, $"{name} is too long: a file can have up to {MAX_FILE_LENGTH:N0} characters.");
            if (text.Contains('\0')) return $"{name} is not a text file.";

            //a backtick in its name would end the label of its block
            list.Add(new AttachedFile(name.Replace('`', '\''), text.TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n')));
        }

        files = list.ToArray();
        return null;
    }

    //A message as the model reads it and its history keeps it: the user's text, then each file in a code block labeled file and its name.
    //The fence is longer than any run of backticks in the file, so none can end the block.
    internal static string WithFiles(string text, AttachedFile[] files) {
        if (files is not { Length: > 0 }) return text;

        StringBuilder builder = new StringBuilder(text);
        foreach (AttachedFile file in files) {
            int longest = 0;
            for (int i = 0, run = 0; i < file.Text.Length; i++) {
                run = file.Text[i] == '`' ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }

            string fence = new string('`', Math.Max(3, longest + 1));
            if (builder.Length > 0) builder.Append("\n\n");
            builder.Append(fence).Append("file ").Append(file.Name).Append('\n').Append(file.Text.TrimEnd('\n')).Append('\n').Append(fence);
        }

        return builder.ToString();
    }

    //A file's block in a message, as WithFiles writes it.
    [GeneratedRegex(@"^(?<fence>`{3,})file (?<name>[^`\n]+)\n(?<text>.*?)\n\k<fence>$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex FileBlock();

    internal static bool HasFiles(string text) => text is not null && FileBlock().IsMatch(text);

    internal static string[] FileNames(string text) => FileBlock().Matches(text).Select(match => match.Groups["name"].Value).ToArray();

    internal static string WithoutFiles(string text) => FileBlock().Replace(text, String.Empty).Trim();

    internal static string WithFileNames(string text) => FileBlock().Replace(text, match => $"[{match.Groups["name"].Value}]");

    //What a title is summarized from: the text of the first message without its files, then their names.
    internal static string TitleText(string text) {
        string[] names = FileNames(text);
        if (names.Length == 0) return text;

        string rest = WithoutFiles(text);
        string attached = $"[{String.Join(", ", names)}]";
        return rest.Length == 0 ? attached : $"{rest}\n\n{attached}";
    }
}

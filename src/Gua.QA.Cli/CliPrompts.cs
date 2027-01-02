using System.Globalization;

namespace Gua.QA.Cli;

internal sealed class CliPrompts(TextReader? input, TextWriter output)
{
    internal static CliPrompts ConsoleSession()
    {
        static bool Enabled(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value &&
            value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
        bool interactive = !Console.IsInputRedirected && !Console.IsErrorRedirected &&
            !Enabled("CI") && !Enabled("GITHUB_ACTIONS") && !Enabled("TF_BUILD");
        return new(interactive ? Console.In : null, Console.Error);
    }

    internal bool Interactive => input != null;
    internal static string Text(string ja, string en) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? ja : en;

    internal async Task<string> AskAsync(string prompt, CancellationToken token)
    {
        if (input == null) throw new InvalidDataException("This operation requires an interactive terminal.");
        token.ThrowIfCancellationRequested();
        output.Write(prompt + " ");
        // Console.In.ReadLineAsync can block synchronously even with a cancellation token.
        var value = await Task.Run(input.ReadLine, token).WaitAsync(token);
        return value?.Trim() ?? throw new OperationCanceledException("Input closed.");
    }

    internal async Task<int> ChooseAsync(string prompt, string[] labels, CancellationToken token, int? fallback = null)
    {
        output.WriteLine(prompt);
        for (int i = 0; i < labels.Length; i++) output.WriteLine($"  {i + 1}. {labels[i]}");
        while (true)
        {
            var reply = await AskAsync(fallback == null ? ">" : $"[{fallback + 1}] >", token);
            if (reply.Length == 0) return fallback ?? throw new OperationCanceledException("No selection.");
            if (int.TryParse(reply, out int index) && index >= 1 && index <= labels.Length) return index - 1;
            int match = Array.FindIndex(labels, label => label.Equals(reply, StringComparison.OrdinalIgnoreCase)
                || label.StartsWith(reply + " (", StringComparison.Ordinal));
            if (match >= 0) return match;
            output.WriteLine(Text("一覧の番号を入力してください。", "Enter a number from the list."));
        }
    }

    internal async Task<string> SelectProfileAsync(Settings settings, string? name, CancellationToken token, bool source = false)
    {
        name ??= settings.EffectiveDefault;
        if (name != null)
        {
            if (!settings.Profiles.ContainsKey(name)) throw new InvalidDataException($"Unknown profile: {name}.");
            return name;
        }
        if (!Interactive)
            throw new InvalidDataException($"Multiple profiles. Specify {(source ? "--from" : "--profile")} <id> or set 'gua-qa profile default <id>'.");
        var ids = settings.Profiles.Keys.ToArray();
        var labels = ids.Select(id => $"{id} ({settings.Profiles[id].Test.Type}, {settings.Profiles[id].Output})").ToArray();
        string prompt = source ? Text("コピー元のプロファイルを選択", "Choose the source profile")
            : Text("プロファイルを選択", "Choose a profile");
        return ids[await ChooseAsync(prompt, labels, token)];
    }
}

namespace WinAutoTask.Setup;

/// <summary>Parsed helper command line. Only fixed verbs and options are accepted.</summary>
public sealed record SetupCommand(string Verb, bool ForUninstall = false, string? Operator = null, bool CurrentOperator = false)
{
    internal PayloadCompression.Mode? Storage { get; init; }
    public const string Usage = """
        WinAutoTask.Setup.exe check [--uninstall]
        WinAutoTask.Setup.exe prepare [--operator <account> | --operator-current | --no-operator]
        WinAutoTask.Setup.exe compact lzx|xpress4k
        WinAutoTask.Setup.exe install [--operator <account> | --operator-current | --no-operator]
        WinAutoTask.Setup.exe rollback
        WinAutoTask.Setup.exe uninstall
        """;

    public static SetupCommand? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return null;
        var verb = args[0];
        var rest = args.Skip(1).ToArray();
        return verb switch
        {
            "check" when rest.Length == 0 => new(verb),
            "check" when rest is ["--uninstall"] => new(verb, ForUninstall: true),
            "compact" when rest is ["lzx"] => new(verb) { Storage = PayloadCompression.Mode.Lzx },
            "compact" when rest is ["xpress4k"] => new(verb) { Storage = PayloadCompression.Mode.Xpress4K },
            "rollback" or "uninstall" when rest.Length == 0 => new(verb),
            "prepare" or "install" => rest switch
            {
                [] or ["--no-operator"] => new(verb),
                ["--operator-current"] => new(verb, CurrentOperator: true),
                ["--operator", var account] when OperatorGroup.IsAcceptableAccountText(account) => new(verb, Operator: account),
                _ => null,
            },
            _ => null,
        };
    }
}

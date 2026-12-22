namespace WinAutoTask.Core;

// Exit codes of the tray agent that the health check reads. Zero also covers a second instance in the same session.
public static class AgentExit
{
    // The sign-in gives programs administrator rights, so the agent never starts there.
    public const int Elevated = 13;
}

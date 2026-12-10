namespace SimpleSync;

internal static class AppVersion
{
    // The release tooling stamps MAJOR.MINOR.PATCH into the app assembly for every platform.
    internal static string Current { get; } = typeof(AppVersion).Assembly.GetName().Version!.ToString(3);
}

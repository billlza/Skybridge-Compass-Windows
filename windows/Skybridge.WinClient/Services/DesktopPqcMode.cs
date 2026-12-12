namespace Skybridge.WinClient.Services;

internal static class DesktopPqcMode
{
    internal const string Automatic = "automatic";
    internal const string MlKem = "ml-kem";
    internal const string XWing = "x-wing";
    internal const string QPeriapt = "q-periapt";
    internal static bool IsValid(string mode) => mode is Automatic or MlKem or XWing or QPeriapt;
}

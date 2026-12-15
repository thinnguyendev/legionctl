using System.Globalization;

namespace LegionCtl.Models;

public static class Loc
{
    public static bool IsVi { get; private set; } = DefaultIsVi();

    public static string CurrentCode => IsVi ? "vi" : "en";

    private static bool DefaultIsVi()
    {
        try
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                .Equals("vi", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    public static void SetLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return;

        IsVi = code.Trim().StartsWith("vi", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string vi, string en) => IsVi ? vi : en;
}

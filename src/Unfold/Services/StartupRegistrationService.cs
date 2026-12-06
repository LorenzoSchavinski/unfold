using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Unfold.Services;

public static class StartupRegistrationService
{
    private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Unfold";
    private const string InvalidExecutableMessage = "Run Unfold.exe directly to enable startup with Windows.";
    public const string StartupArgument = "--startup";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            return runKey?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return false;
        }
    }

    public static bool TrySetEnabled(bool enabled, out string? errorMessage)
    {
        errorMessage = null;

        try
        {
            if (enabled)
            {
                if (!TryGetValidExecutablePath(out string exePath))
                {
                    errorMessage = InvalidExecutableMessage;
                    return false;
                }

                using RegistryKey? runKey = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath, writable: true);
                if (runKey is null)
                {
                    errorMessage = "Could not open Windows startup registry key.";
                    return false;
                }

                runKey.SetValue(RunValueName, FormatCommandLine(exePath), RegistryValueKind.String);
                return true;
            }

            using RegistryKey? existingKey = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true);
            existingKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public static void RefreshPathIfEnabled()
    {
        if (!TryGetValidExecutablePath(out string exePath))
        {
            return;
        }

        try
        {
            using RegistryKey? readKey = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            if (readKey?.GetValue(RunValueName) is not string currentValue || string.IsNullOrWhiteSpace(currentValue))
            {
                return;
            }

            string expectedValue = FormatCommandLine(exePath);
            if (string.Equals(currentValue, expectedValue, StringComparison.Ordinal))
            {
                return;
            }

            using RegistryKey? writeKey = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true);
            writeKey?.SetValue(RunValueName, expectedValue, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
        }
    }

    private static bool TryGetValidExecutablePath(out string exePath)
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath) ||
            !processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            exePath = string.Empty;
            return false;
        }

        exePath = processPath;
        return true;
    }

    private static string FormatCommandLine(string exePath) => $"\"{exePath}\" {StartupArgument}";
}

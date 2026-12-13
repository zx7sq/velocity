using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Velocity;

internal static class GameLauncher
{
    private const string ClientPath = @"NVIDIA Corporation\GeForceNOW\CEF\GeForceNOW.exe";

    private static string? FindClient()
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];
        return roots.Where(Path.IsPathFullyQualified)
            .Select(root => Path.Combine(root, ClientPath))
            .FirstOrDefault(File.Exists);
    }

    internal static bool IsInstalled => FindClient() is not null;

    internal static void Validate(string shortcut) => ReadRoute(shortcut, FindClient());

    internal static void Launch(string? shortcut, bool fortnite = false)
    {
        string? client = FindClient();
        if (client is null)
        {
            Process.Start(new ProcessStartInfo("https://play.geforcenow.com/") { UseShellExecute = true })?.Dispose();
            return;
        }

        var start = new ProcessStartInfo(client)
        {
            WorkingDirectory = Path.GetDirectoryName(client)!,
            UseShellExecute = false
        };
        if (!string.IsNullOrWhiteSpace(shortcut))
            start.ArgumentList.Add("--url-route=" + ReadRoute(shortcut, client));
        else if (fortnite)
            start.ArgumentList.Add("--url-route=#?cmsId=" + CloudSession.Fortnite + "&launchSource=External");

        Process.Start(start)?.Dispose();
    }

    private static string ReadRoute(string shortcut, string? client)
    {
        if (client is null)
            throw new InvalidOperationException("Install GeForce NOW for Windows before linking games.");
        if (!string.Equals(Path.GetExtension(shortcut), ".lnk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a Windows .lnk game shortcut created by GeForce NOW.");
        if (!File.Exists(shortcut))
            throw new FileNotFoundException("The game shortcut is missing. Link it again or clear the shortcut.");

        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows Script Host is unavailable. Open GeForce NOW directly.");
        object? shell = null, link = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            link = ((dynamic)shell!).CreateShortcut(Path.GetFullPath(shortcut));
            string target = ((dynamic)link!).TargetPath;
            string arguments = ((dynamic)link).Arguments;
            if (!string.Equals(target, client, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose a game shortcut that opens the installed GeForce NOW client.");

            // Extract only the game route. Never execute the shortcut or forward arbitrary switches.
            var match = Regex.Match(arguments,
                @"(?:^|\s)--url-route=(?:""(?<route>#\?[^""\r\n]+)""|(?<route>#\?[^\s""]+))(?=\s|$)");
            string route = match.Groups["route"].Value;
            if (!Regex.IsMatch(route, @"(?:\?|&)cmsId=\d+(?:&|$)"))
                throw new InvalidDataException("Open the game's details in GeForce NOW and create a desktop shortcut for that game.");
            return route;
        }
        catch (COMException ex)
        {
            throw new InvalidDataException("Windows could not read this shortcut. Recreate it in GeForce NOW.", ex);
        }
        finally
        {
            if (link is not null) Marshal.ReleaseComObject(link);
            if (shell is not null) Marshal.ReleaseComObject(shell);
        }
    }
}

// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LinuxMadeSane.Application.Services;
using QRCoder;

namespace LinuxMadeSane.Web.Services;

public static class InstallationAdministratorConsole
{
    public static async Task<int> RunAsync(IServiceProvider services, string command)
    {
        if (command is not ("prepare" or "fresh" or "recover" or "recover-mfa" or "console-setup")) return 2;
        var installation = services.GetRequiredService<InstallationAdministrator>();
        if (command == "prepare")
        {
            await installation.PrepareFreshAsync();
            return 0;
        }
        var terminal = !Console.IsInputRedirected && !Console.IsOutputRedirected;
        if (!terminal && command != "fresh")
        {
            Console.Error.WriteLine("Run recovery interactively from a privileged Linux terminal.");
            return 1;
        }
        var minutes = int.TryParse(Environment.GetEnvironmentVariable("LMS_RECOVERY_TTL_MINUTES"), out var ttl)
            ? Math.Clamp(ttl, 5, 240) : 10;
        if (command == "console-setup")
        {
            using var scope = services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<LocalAccessRecoveryService>().RevokeTemporarySetupAsync();
            var bundle = await installation.IssueConsoleSetupAsync(minutes);
            var setupUrl = IsLinuxVirtualConsole ? GetLocalConsoleSetupUrl(services.GetRequiredService<IConfiguration>()) : null;
            if (IsLinuxVirtualConsole && Environment.GetEnvironmentVariable("LMS_NATIVE_QR_PIPE") == "1")
            {
                using var pipe = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(3, ownsHandle: false), FileAccess.Write);
                using var matrix = new StreamWriter(pipe, System.Text.Encoding.ASCII);
                WriteConsoleSetup(Console.Out, bundle, minutes, 0, 0, setupUrl, matrix);
            }
            else
                WriteConsoleSetup(Console.Out, bundle, minutes, Console.WindowWidth, Console.WindowHeight, setupUrl);
            return 0;
        }
        var code = await installation.IssueCodeAsync(command != "fresh", minutes);
        if (code == null)
        {
            Console.WriteLine("Installation Administrator credentials were not issued. Existing installation state was preserved.");
            return command != "fresh" ? 1 : 0;
        }
        if (!terminal)
        {
            Console.WriteLine("Open a privileged terminal and run sudo /usr/local/sbin/linux-made-sane-installation-admin recover to get the one-time browser setup code.");
            return 0;
        }
        Console.WriteLine($"Installation security code: {code}  (single use, {minutes} minutes)");
        if (command == "recover-mfa") Console.WriteLine("The existing authenticator remains active until the replacement is verified.");
        var alreadyEnrolled = (await installation.StatusAsync())?.RequiresMfa == true;
        if (alreadyEnrolled && command != "recover-mfa")
            Console.WriteLine("The existing authenticator is required.");
        else
        {
            Console.Write(command == "recover-mfa" ? "Replace the installation authenticator? [Y/n] " : "Enrol an authenticator now? [Y/n] ");
            var answer = Console.ReadLine();
            if (answer != null && (answer.Trim() == "" || answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
                answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                var secret = TotpAuthenticator.GenerateSecret();
                var label = $"LMS – {Environment.MachineName.Split('.')[0]} – {InstallationAdministrator.Name}";
                var uri = BuildSetupUri(secret);
                alreadyEnrolled |= await VerifyEnrolmentAsync(installation, code, secret, uri, label, replace: command == "recover-mfa");
            }
            if (!alreadyEnrolled) Console.WriteLine("MFA was not activated. Continue with browser setup.");
            else if (command == "recover-mfa") Console.WriteLine("Authenticator protection is active.");
        }
        Console.WriteLine("Open the LMS /setup URL and sign in as Installation Administrator. Create a permanent administrator, sign in with that account, then retire the installation identity under User Credentials → LMS Accounts.");
        return 0;
    }

    private static string BuildSetupUri(string secret)
    {
        var label = $"LMS – {Environment.MachineName.Split('.')[0]} – {InstallationAdministrator.Name}";
        return $"otpauth://totp/{Uri.EscapeDataString(label)}?secret={secret}";
    }

    private static bool IsLinuxVirtualConsole =>
        string.Equals(Environment.GetEnvironmentVariable("TERM"), "linux", StringComparison.Ordinal);

    private static string GetLocalConsoleSetupUrl(IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Setup:RequireHttps"))
        {
            var binding = Environment.GetEnvironmentVariable("ASPNETCORE_URLS")?.Split(';')[0];
            var port = Uri.TryCreate(binding, UriKind.Absolute, out var address) ? address.Port : 5080;
            return $"http://localhost:{port}/setup (via SSH port forwarding)";
        }

        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                              network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(network => network.GetIPProperties());
        var host = interfaces
            .OrderByDescending(network => network.GatewayAddresses.Any(gateway =>
                !gateway.Address.Equals(IPAddress.Any) && !gateway.Address.Equals(IPAddress.IPv6Any)))
            .SelectMany(network => network.UnicastAddresses
                .Select(unicast => unicast.Address)
                .Where(address => !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal)
                .OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            .FirstOrDefault()?.ToString() ?? Environment.MachineName;
        return new UriBuilder(Uri.UriSchemeHttps, host, configuration.GetValue<int?>("Setup:HttpsPort") ?? 5443, "/setup").Uri.AbsoluteUri;
    }

    internal static void WriteConsoleSetup(TextWriter output, ConsoleSetupCredentials bundle, int minutes, int width, int height, string? localConsoleUrl = null, TextWriter? nativeMatrix = null)
    {
        var uri = BuildSetupUri(bundle.Secret);
        using var compact = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.L);
        var codeLine = $"Setup code: {bundle.Code} (valid for {minutes} minutes)";
        if (localConsoleUrl != null)
        {
            var urlLine = $"Open {localConsoleUrl}";
            if (nativeMatrix != null)
            {
                nativeMatrix.WriteLine(urlLine);
                nativeMatrix.WriteLine(codeLine);
                foreach (var row in compact.ModuleMatrix)
                    foreach (bool dark in row)
                        nativeMatrix.Write(dark ? '1' : '0');
                return;
            }

            output.WriteLine(urlLine);
            output.WriteLine(codeLine);
            // Leave room for wrapped text and the returning shell prompt.
            if (width > 0)
            {
                var textRows = (urlLine.Length + width - 1) / width + (codeLine.Length + width - 1) / width;
                TryWriteLinuxConsoleQr(output, compact, width, height - textRows - 2);
            }
            return;
        }

        using var preferred = QRCodeGenerator.GenerateQrCode(uri + "&issuer=LMS", QRCodeGenerator.ECCLevel.M);
        output.WriteLine(compact.ModuleMatrix.Count < width
            ? "Open /setup. Enter the setup code, or scan the QR and enter the six-digit authenticator number."
            : "Open /setup and enter the setup code.");
        output.WriteLine(codeLine);
        TryDrawQr(output, preferred, compact, width, height);
    }

    private static bool TryWriteLinuxConsoleQr(TextWriter output, QRCodeData qr, int width, int availableRows)
    {
        var size = qr.ModuleMatrix.Count;
        if (size * 2 >= width || size > availableRows) return false;
        // Virtual console fonts can substitute hashes for Unicode half-blocks.
        WriteQr(output, qr, includeWebImage: false);
        return true;
    }

    private static bool TryDrawQr(TextWriter output, QRCodeData preferred, QRCodeData compact, int width, int height)
    {
        if (TryWriteConsoleQr(output, preferred, compact, width, height)) return true;
        if (compact.ModuleMatrix.Count >= width) return false;
        WriteCompactQr(output, compact);
        return true;
    }

    private static void WriteCompactQr(TextWriter output, QRCodeData qr)
    {
        var rows = qr.ModuleMatrix;
        WriteTerminalQrImage(output, qr, rowsPerLine: 2);
        // Equal halves are plain background cells. Mixed halves need only one glyph.
        for (var y = 0; y < rows.Count; y += 2)
        {
            string? colour = null;
            for (var x = 0; x < rows.Count; x++)
            {
                var top = rows[y][x];
                var bottom = y + 1 < rows.Count && rows[y + 1][x];
                var next = top == bottom ? (top ? "\x1b[40m" : "\x1b[47m") : (top ? "\x1b[30;47m" : "\x1b[37;40m");
                if (colour != next) output.Write(next);
                colour = next;
                output.Write(top == bottom ? ' ' : '▀');
            }
            output.WriteLine("\x1b[0m");
        }
    }

    private static string ReadCode()
    {
        var digits = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.R && digits.Length == 0) { Console.WriteLine(); return "R"; }
            if (key.KeyChar == '\u0004') { Console.WriteLine(); return string.Empty; }
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return digits.ToString(); }
            if (key.Key == ConsoleKey.Backspace && digits.Length > 0) digits.Length--;
            else if (char.IsAsciiDigit(key.KeyChar) && digits.Length < 7) digits.Append(key.KeyChar);
        }
    }

    private static async Task<bool> VerifyEnrolmentAsync(InstallationAdministrator installation, string code, string secret, string uri, string label, bool replace)
    {
        // Six digits, SHA-1 and a 30-second period are the standard otpauth defaults.
        using var preferred = QRCodeGenerator.GenerateQrCode(uri + "&issuer=LMS", QRCodeGenerator.ECCLevel.M);
        using var compact = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.L);
        bool Draw() => IsLinuxVirtualConsole
            ? TryWriteLinuxConsoleQr(Console.Out, compact, Console.WindowWidth, Console.WindowHeight - 1)
            : TryDrawQr(Console.Out, preferred, compact, Console.WindowWidth, Console.WindowHeight);

        Console.WriteLine(label);
        Console.WriteLine($"Manual setup key: {TotpAuthenticator.FormatManualEntryKey(secret)}");
        const string resize = "Widen the terminal and press R to redraw the QR code.";
        if (!Draw()) Console.WriteLine(resize);

        for (var attempt = 0; attempt < 3;)
        {
            Console.Write("Six-digit authenticator code (Enter to skip): ");
            var otp = ReadCode();
            if (otp == "R")
            {
                if (!Draw()) Console.WriteLine(resize);
                continue;
            }
            if (otp.Length == 0) break;
            if (await installation.EnrolAsync(code, secret, otp, replace))
            {
                Console.WriteLine("MFA verified. At sign-in use the next authenticator number.");
                return true;
            }
            attempt++;
            Console.WriteLine("Code rejected. Check the current number and the server clock.");
        }
        return false;
    }

    internal static bool TryWriteConsoleQr(TextWriter output, QRCodeData preferred, QRCodeData compact, int width, int height)
    {
        // Leave a column to avoid automatic line wrapping and a row for the PIN prompt.
        bool Fits(QRCodeData qr) => qr.ModuleMatrix.Count * 2 < width && qr.ModuleMatrix.Count < height;
        var qr = Fits(preferred) ? preferred : compact;
        if (!Fits(qr)) return false;
        WriteQr(output, qr);
        return true;
    }

    internal static void WriteQr(TextWriter output, QRCodeData qr, bool includeWebImage = true)
    {
        if (includeWebImage) WriteTerminalQrImage(output, qr, rowsPerLine: 1);
        // Two background-coloured spaces produce a square with ordinary 8×16 console cells.
        foreach (var row in qr.ModuleMatrix)
        {
            bool? previous = null;
            foreach (bool dark in row)
            {
                if (dark != previous) output.Write(dark ? "\u001b[40m" : "\u001b[47m");
                output.Write("  ");
                previous = dark;
            }
            output.WriteLine("\u001b[0m");
        }
    }

    private static void WriteTerminalQrImage(TextWriter output, QRCodeData qr, int rowsPerLine)
    {
        // The LMS web terminal draws square modules. Other terminals ignore this
        // OSC command and display the coloured cells that follow it.
        var command = new System.Text.StringBuilder("\u001b]777;lms-qr;")
            .Append(rowsPerLine == 1 ? '1' : '2').Append(';');
        foreach (var row in qr.ModuleMatrix)
            foreach (bool dark in row)
                command.Append(dark ? '1' : '0');
        output.Write(command.Append("\u001b\\").ToString());
    }
}

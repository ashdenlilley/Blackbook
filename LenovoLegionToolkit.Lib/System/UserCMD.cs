using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.Tuning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace LenovoLegionToolkit.Lib.System;

/// <summary>
/// Runs a program as the signed-in user, without this process's administrator rights.
/// Use it for anything named in a file the user can write to. It throws rather than run the program elevated.
/// </summary>
public static class UserCMD
{
    private static readonly TimeSpan ShellTimeout = TimeSpan.FromSeconds(30);

    public static async Task<(int, string)> RunAsync(string file, string arguments, bool createNoWindow = true, bool waitForExit = true, Dictionary<string, string?>? environment = null, CancellationToken token = default)
    {
        Log.Instance.Trace($"Running as user... [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}]");

        using var userToken = await GetShellTokenAsync(token).ConfigureAwait(false);

        var captureOutput = createNoWindow && waitForExit;
        using var output = captureOutput ? new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable) : null;
        using var error = captureOutput ? new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable) : null;

        using var process = Start(userToken, file, arguments, createNoWindow, environment, output?.ClientSafePipeHandle, error?.ClientSafePipeHandle);

        output?.DisposeLocalCopyOfClientHandle();
        error?.DisposeLocalCopyOfClientHandle();

        if (!waitForExit)
            return (-1, string.Empty);

        // Both pipes are read while the program runs, a full pipe would block it forever.
        var outputTask = ReadToEndAsync(output, token);
        var errorTask = ReadToEndAsync(error, token);

        await Task.Run(() => WaitHandle.WaitAny([process, token.WaitHandle]), CancellationToken.None).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        PInvoke.GetExitCodeProcess(process.SafeWaitHandle, out var exitCode);
        var result = await outputTask.ConfigureAwait(false);
        await errorTask.ConfigureAwait(false);

        Log.Instance.Trace($"Ran as user [file={file}, argument={arguments}, exitCode={(int)exitCode}, output={result}]");

        return ((int)exitCode, result);
    }

    private static async Task<string> ReadToEndAsync(Stream? stream, CancellationToken token)
    {
        if (stream is null)
            return string.Empty;

        // Code page 0 is the system ANSI code page, which is what Process uses in an app without a console.
        using var reader = new StreamReader(stream, CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8);
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private static async Task<SafeFileHandle> GetShellTokenAsync(CancellationToken token)
    {
        // At sign-in this app can be up before the desktop is.
        var deadline = Environment.TickCount64 + (long)ShellTimeout.TotalMilliseconds;
        while (PInvoke.GetShellWindow().IsNull && Environment.TickCount64 < deadline)
            await Task.Delay(500, token).ConfigureAwait(false);

        return GetShellToken();
    }

    private static unsafe SafeFileHandle GetShellToken()
    {
        uint processId = 0;
        if (PInvoke.GetWindowThreadProcessId(PInvoke.GetShellWindow(), &processId) == 0 || processId == 0)
            throw new InvalidOperationException("The desktop shell is not running, refusing to run a program with administrator rights");

        using var shell = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (shell.IsInvalid)
            throw LastError("OpenProcess");

        if (!PInvoke.OpenProcessToken(shell, TOKEN_ACCESS_MASK.TOKEN_DUPLICATE | TOKEN_ACCESS_MASK.TOKEN_QUERY, out var shellToken))
            throw LastError("OpenProcessToken");

        using (shellToken)
        {
            TOKEN_ELEVATION elevation;
            uint size;
            if (!PInvoke.GetTokenInformation((HANDLE)shellToken.DangerousGetHandle(), TOKEN_INFORMATION_CLASS.TokenElevation, &elevation, (uint)sizeof(TOKEN_ELEVATION), &size))
                throw LastError("GetTokenInformation");

            if (elevation.TokenIsElevated != 0)
                throw new InvalidOperationException("The desktop shell has administrator rights itself, refusing to run a program with them");

            const TOKEN_ACCESS_MASK access = TOKEN_ACCESS_MASK.TOKEN_QUERY
                                             | TOKEN_ACCESS_MASK.TOKEN_DUPLICATE
                                             | TOKEN_ACCESS_MASK.TOKEN_ASSIGN_PRIMARY
                                             | TOKEN_ACCESS_MASK.TOKEN_ADJUST_DEFAULT
                                             | TOKEN_ACCESS_MASK.TOKEN_ADJUST_SESSIONID;
            if (!PInvoke.DuplicateTokenEx(shellToken, access, null, SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, TOKEN_TYPE.TokenPrimary, out var primaryToken))
                throw LastError("DuplicateTokenEx");

            return primaryToken;
        }
    }

    private static unsafe EventWaitHandle Start(SafeFileHandle userToken, string file, string arguments, bool createNoWindow, Dictionary<string, string?>? environment, SafeHandle? output, SafeHandle? error)
    {
        var inherited = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value);
        var environmentBlock = ProcessStartText.EnvironmentBlock(inherited, environment);

        // Windows may write to the command line, so it gets a buffer of its own.
        var commandLine = (ProcessStartText.CommandLine(FindFile(file), arguments) + '\0').ToCharArray();

        var startupInfo = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
        var flags = PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT;

        if (createNoWindow)
        {
            // This API can ignore CREATE_NO_WINDOW, hence the hidden window as well.
            flags |= PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW;
            startupInfo.dwFlags |= STARTUPINFOW_FLAGS.STARTF_USESHOWWINDOW;
        }

        if (output is not null && error is not null)
        {
            startupInfo.dwFlags |= STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
            startupInfo.hStdOutput = (HANDLE)output.DangerousGetHandle();
            startupInfo.hStdError = (HANDLE)error.DangerousGetHandle();
        }

        PROCESS_INFORMATION processInformation;
        fixed (char* commandLinePtr = commandLine)
        fixed (char* environmentPtr = environmentBlock)
        {
            if (!PInvoke.CreateProcessWithToken((HANDLE)userToken.DangerousGetHandle(), 0, null, commandLinePtr, flags, environmentPtr, null, &startupInfo, &processInformation))
                throw LastError($"Starting \"{file}\" without administrator rights");
        }

        PInvoke.CloseHandle(processInformation.hThread);

        return new EventWaitHandle(false, EventResetMode.ManualReset) { SafeWaitHandle = new SafeWaitHandle(processInformation.hProcess, true) };
    }

    // The program is started by a Windows service on our behalf, so names on the user's PATH are looked up here.
    private static unsafe string FindFile(string file)
    {
        file = file.Trim().Trim('"');

        var buffer = new char[short.MaxValue];
        fixed (char* filePtr = file)
        fixed (char* extensionPtr = ".exe")
        fixed (char* bufferPtr = buffer)
        {
            var length = PInvoke.SearchPath(null, filePtr, extensionPtr, (uint)buffer.Length, bufferPtr, null);
            return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : file;
        }
    }

    private static Win32Exception LastError(string description)
    {
        var exception = new Win32Exception(Marshal.GetLastPInvokeError());
        return new Win32Exception(exception.NativeErrorCode, $"{description} failed: {exception.Message}");
    }
}

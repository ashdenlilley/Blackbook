using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>
/// Applies tuning that may make the laptop unstable, and undoes it unless the user types "keep" in time.
/// The app window talks to it the same way, so a closed input is an undo as well.
/// </summary>
public static class Trial
{
    public const string KeepWord = "keep";
    public const string Undone = "Undone; the previous values are back.";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <param name="apply">Must leave no new values behind when it throws.</param>
    /// <param name="undo">Restores the previous values, throws when it could not.</param>
    /// <returns>Whether the user kept the new values.</returns>
    public static bool Run(TuningKind kind, Action apply, Action undo, TextReader input, TextWriter output, TimeProvider? time, CancellationToken stop)
    {
        var trial = new TuningTrial(kind, Timeout, time);

        // Closing the terminal must undo the tuning instead of ending the process half way.
        using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Undo);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Undo);
        using var cancel = stop.Register(trial.Undo);

        var result = trial.RunAsync(
            () =>
            {
                apply();
                return Task.FromResult(true);
            },
            t =>
            {
                Say($"Applied for {Timeout.TotalSeconds:0} seconds. Type \"{KeepWord}\" and press Enter to keep it; anything else undoes it.");
                new Thread(() => ReadAnswer(t)) { IsBackground = true }.Start();
            },
            () => Task.CompletedTask,
            () =>
            {
                undo();
                return Task.FromResult(true);
            }).GetAwaiter().GetResult();

        var kept = result == TuningTrialResult.Kept;
        Say(kept ? "Kept. A restart clears it, unless you save it with \"blackbook tuning save\"." : Undone);
        return kept;

        void Undo(PosixSignalContext context)
        {
            context.Cancel = true;
            trial.Undo();
        }

        void ReadAnswer(TuningTrial t)
        {
            string? answer;
            try
            {
                answer = input.ReadLine();
            }
            catch (IOException)
            {
                answer = null;
            }

            if (answer?.Trim() == KeepWord)
                t.Keep();
            else
                t.Undo();
        }

        // The terminal may be gone, which must not get in the way of the undo.
        void Say(string text)
        {
            try
            {
                output.WriteLine(text);
                output.Flush();
            }
            catch (IOException) { }
        }
    }
}

using System;
using System.CommandLine;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.CLI;

/// <summary>The "time" and "compare-times" commands of llt.</summary>
public static class TimeCommandLine
{
    public static Command BuildTimeCommand()
    {
        var labelOption = new Option<string>("--label", "Name of the test, used by compare-times") { IsRequired = true };
        var runsOption = new Option<int>("--runs", () => TimeCommands.DefaultRuns, "How often to run the command");
        runsOption.AddValidator(result =>
        {
            if (result.Tokens.Count == 1 && int.TryParse(result.Tokens[0].Value, out var runs) && runs < 1)
                result.ErrorMessage = "--runs should be 1 or more";
        });
        var prepareOption = new Option<string?>("--prepare", "Command line for cmd that runs before each run and is not timed");
        var fileOption = new Option<string>("--file", () => TimeCommands.DefaultFile, "Results file that the test is added to");
        var commandArgument = new Argument<string[]>("command", "The command and its arguments, after --") { Arity = ArgumentArity.OneOrMore };

        var cmd = new Command("time", "Time a command several times, with the CPU temperature, and save the result; Ctrl+C stops");
        cmd.AddOption(labelOption);
        cmd.AddOption(runsOption);
        cmd.AddOption(prepareOption);
        cmd.AddOption(fileOption);
        cmd.AddArgument(commandArgument);
        cmd.SetHandler(async context =>
        {
            using var machine = new Machine();
            context.ExitCode = await TimeCommands.TimeAsync(machine,
                context.ParseResult.GetValueForOption(labelOption)!,
                context.ParseResult.GetValueForArgument(commandArgument),
                context.ParseResult.GetValueForOption(runsOption),
                context.ParseResult.GetValueForOption(prepareOption),
                context.ParseResult.GetValueForOption(fileOption),
                Console.Out, Console.Error, stop: context.GetCancellationToken());
        });

        return cmd;
    }

    public static Command BuildCompareCommand()
    {
        var labelArgument = new Argument<string[]>("label", "Labels of the tests") { Arity = ArgumentArity.OneOrMore };
        var fileOption = new Option<string[]>("--file", () => [TimeCommands.DefaultFile], "Results file; repeat it to use several");

        var cmd = new Command("compare-times", "Show all timed tests with these labels side by side");
        cmd.AddArgument(labelArgument);
        cmd.AddOption(fileOption);
        cmd.SetHandler(context => context.ExitCode = TimeCommands.Compare(
            context.ParseResult.GetValueForArgument(labelArgument),
            context.ParseResult.GetValueForOption(fileOption)!,
            Console.Out, Console.Error));

        return cmd;
    }
}

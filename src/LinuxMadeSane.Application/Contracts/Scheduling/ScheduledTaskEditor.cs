// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.ComponentModel.DataAnnotations;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Application.Contracts.Updates;

namespace LinuxMadeSane.Application.Contracts.Scheduling;

public sealed class ScheduledTaskEditor : IValidatableObject
{
    private const string RootUserName = "root";

    public Guid? Id { get; set; }

    [Required]
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    public ScheduledTaskKind TaskKind { get; set; } = ScheduledTaskKind.ShellCommand;

    public ScheduledTaskScheduleMode ScheduleMode { get; set; } = ScheduledTaskScheduleMode.Daily;

    public int? Minute { get; set; } = 0;

    public int? Hour { get; set; } = 3;

    public int? DayOfMonth { get; set; } = 1;

    public string DaysOfWeekCsv { get; set; } = "1";

    public string CustomCronExpression { get; set; } = string.Empty;

    [Required]
    public string RunAsUser { get; set; } = RootUserName;

    public string WorkingDirectory { get; set; } = string.Empty;

    public Guid? RunbookId { get; set; }

    public string CommandText { get; set; } = string.Empty;

    public string ScriptPath { get; set; } = string.Empty;

    public LinuxMadeSane.Core.Models.Scheduling.ScheduledScriptOutcomes ScriptOutcomes { get; set; } = new();

    public string ScriptArguments { get; set; } = string.Empty;

    public string SourcePath { get; set; } = string.Empty;

    public string DestinationPath { get; set; } = string.Empty;

    public bool CopyRecursive { get; set; } = true;

    public bool CopyPreserveAttributes { get; set; } = true;

    public bool CopyDeleteSourceAfterCopy { get; set; }

    public string MatchPatternsCsv { get; set; } = string.Empty;

    public bool MatchCaseInsensitive { get; set; }

    public ScheduledTaskAgeFilterMode AgeFilterMode { get; set; }

    public int? AgeFilterValue { get; set; }

    public ScheduledTaskAgeUnit AgeFilterUnit { get; set; } = ScheduledTaskAgeUnit.Days;

    public bool CleanupDeleteFiles { get; set; } = true;

    public bool CleanupDeleteDirectories { get; set; }

    public bool UpdatePackageLists { get; set; } = true;

    public bool UpgradeInstalledPackages { get; set; } = true;

    public bool RemoveUnusedPackages { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult("Task name is required.", [nameof(Name)]);
        }

        if (string.IsNullOrWhiteSpace(RunAsUser))
        {
            yield return new ValidationResult("Pick the Linux user that should run this task.", [nameof(RunAsUser)]);
        }

        if (TaskKind == ScheduledTaskKind.ShellScript)
            foreach (var error in LinuxMadeSane.Application.Services.ScheduledScriptExecution.Validate(ScriptOutcomes))
                yield return new ValidationResult(error, [nameof(ScriptOutcomes)]);

        foreach (var result in ValidateSchedule())
        {
            yield return result;
        }

        foreach (var result in ValidateTaskKind())
        {
            yield return result;
        }

        foreach (var result in ValidateSelectionFilters())
        {
            yield return result;
        }
    }

    private IEnumerable<ValidationResult> ValidateSchedule()
    {
        switch (ScheduleMode)
        {
            case ScheduledTaskScheduleMode.Interval:
                if (!IsRangedInteger(Hour, 0, 23) || !IsRangedInteger(Minute, 0, 59) || (Hour ?? 0) * 60 + (Minute ?? 0) < 1)
                    yield return new ValidationResult("Choose an interval between 1 minute and 23 hours 59 minutes.", [nameof(Hour), nameof(Minute)]);
                break;
            case ScheduledTaskScheduleMode.Hourly:
                foreach (var result in ValidateMinute(nameof(Minute)))
                {
                    yield return result;
                }

                break;
            case ScheduledTaskScheduleMode.Daily:
                foreach (var result in ValidateHourAndMinute())
                {
                    yield return result;
                }

                break;
            case ScheduledTaskScheduleMode.Weekly:
                foreach (var result in ValidateHourAndMinute())
                {
                    yield return result;
                }

                if (!TryParseWeekdays(DaysOfWeekCsv, out _))
                {
                    yield return new ValidationResult(
                        "Choose at least one weekday for a weekly task.",
                        [nameof(DaysOfWeekCsv)]);
                }

                break;
            case ScheduledTaskScheduleMode.Monthly:
                foreach (var result in ValidateHourAndMinute())
                {
                    yield return result;
                }

                if (!IsRangedInteger(DayOfMonth, 1, 31))
                {
                    yield return new ValidationResult(
                        "Monthly tasks need a day of month between 1 and 31.",
                        [nameof(DayOfMonth)]);
                }

                break;
            case ScheduledTaskScheduleMode.CustomCron:
                if (string.IsNullOrWhiteSpace(CustomCronExpression) || !LooksLikeCronExpression(CustomCronExpression))
                {
                    yield return new ValidationResult(
                        "Enter a valid cron expression or cron nickname.",
                        [nameof(CustomCronExpression)]);
                }

                break;
            case ScheduledTaskScheduleMode.Reboot:
                break;
        }
    }

    private IEnumerable<ValidationResult> ValidateTaskKind()
    {
        switch (TaskKind)
        {
            case ScheduledTaskKind.ServiceStart:
            case ScheduledTaskKind.ServiceStop:
            case ScheduledTaskKind.ServiceRestart:
                // Service tasks store the unit name in the existing task payload.
                // Accept a single service unit, never systemctl options or shell text.
                if (!System.Text.RegularExpressions.Regex.IsMatch(CommandText,
                        @"\A[A-Za-z0-9_][A-Za-z0-9_.:@\\-]*\.service\z"))
                    yield return new ValidationResult("Choose a system service.", [nameof(CommandText)]);
                if (!RunAsUser.Equals(RootUserName, StringComparison.Ordinal))
                    yield return new ValidationResult("System service tasks must run as root.", [nameof(RunAsUser)]);
                break;
            case ScheduledTaskKind.HostPackageUpdates:
                if (Id != HostUpdateScheduleSettings.TaskId || RunAsUser != RootUserName || !string.IsNullOrEmpty(CommandText))
                    yield return new ValidationResult("Configure package updates from Updates → Schedule.");
                if (ScheduleMode is not (ScheduledTaskScheduleMode.Hourly or ScheduledTaskScheduleMode.Daily
                    or ScheduledTaskScheduleMode.Weekly or ScheduledTaskScheduleMode.Monthly or ScheduledTaskScheduleMode.CustomCron))
                    yield return new ValidationResult("Choose a recurring package update schedule.");
                if (ScheduleMode == ScheduledTaskScheduleMode.CustomCron && !IsNumericUpdateCron(CustomCronExpression))
                    yield return new ValidationResult("Use five numeric cron fields, for example 15 2 * * 1-5.");
                break;
            case ScheduledTaskKind.AddressListRefresh:
                if (!LinuxMadeSane.Core.Abstractions.NetworkAliasName.Valid(CommandText) || RunAsUser != RootUserName)
                    yield return new ValidationResult("Choose a saved address list and the scheduler service account.", [nameof(CommandText)]);
                if (ScheduleMode is not (ScheduledTaskScheduleMode.Hourly or ScheduledTaskScheduleMode.Daily or ScheduledTaskScheduleMode.Weekly or ScheduledTaskScheduleMode.Monthly))
                    yield return new ValidationResult("Choose an hourly, daily, weekly or monthly blocklist refresh.", [nameof(ScheduleMode)]);
                break;
            case ScheduledTaskKind.HostBackup:
                if (!Guid.TryParse(CommandText, out _) || RunAsUser != RootUserName)
                    yield return new ValidationResult("Host backups require a saved backup set and root execution.", [nameof(CommandText)]);
                break;
            case ScheduledTaskKind.ShellCommand:
                if (string.IsNullOrWhiteSpace(CommandText))
                {
                    yield return new ValidationResult("Shell command tasks need a command.", [nameof(CommandText)]);
                }
                else if (ContainsLineBreak(CommandText))
                {
                    yield return new ValidationResult("Shell command tasks must stay on one line.", [nameof(CommandText)]);
                }

                break;
            case ScheduledTaskKind.Runbook:
                if (!RunbookId.HasValue && string.IsNullOrWhiteSpace(CommandText))
                {
                    yield return new ValidationResult("Choose a runbook for this task.", [nameof(CommandText)]);
                }

                break;
            case ScheduledTaskKind.ShellScript:
                if (string.IsNullOrWhiteSpace(ScriptPath))
                {
                    yield return new ValidationResult("Script tasks need a script path.", [nameof(ScriptPath)]);
                }

                if (ContainsLineBreak(ScriptArguments))
                {
                    yield return new ValidationResult("Script arguments must stay on one line.", [nameof(ScriptArguments)]);
                }

                break;
            case ScheduledTaskKind.FileCopy:
                if (string.IsNullOrWhiteSpace(SourcePath))
                {
                    yield return new ValidationResult("Copy tasks need a source path.", [nameof(SourcePath)]);
                }

                if (string.IsNullOrWhiteSpace(DestinationPath))
                {
                    yield return new ValidationResult("Copy tasks need a destination path.", [nameof(DestinationPath)]);
                }

                break;
            case ScheduledTaskKind.Cleanup:
                if (string.IsNullOrWhiteSpace(SourcePath))
                {
                    yield return new ValidationResult("Cleanup tasks need a target path.", [nameof(SourcePath)]);
                }

                if (SourcePath.Trim().Equals("/", StringComparison.Ordinal))
                {
                    yield return new ValidationResult("Cleanup tasks cannot target the filesystem root directly.", [nameof(SourcePath)]);
                }

                if (!CleanupDeleteFiles && !CleanupDeleteDirectories)
                {
                    yield return new ValidationResult(
                        "Pick whether cleanup should remove files, folders, or both.",
                        [nameof(CleanupDeleteFiles), nameof(CleanupDeleteDirectories)]);
                }

                if (string.IsNullOrWhiteSpace(MatchPatternsCsv) && AgeFilterMode == ScheduledTaskAgeFilterMode.Any)
                {
                    yield return new ValidationResult(
                        "Cleanup tasks need a name or extension filter, an age rule, or both.",
                        [nameof(MatchPatternsCsv), nameof(AgeFilterMode)]);
                }

                break;
            case ScheduledTaskKind.SystemUpdate:
                if (!RunAsUser.Equals(RootUserName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return new ValidationResult(
                        "System update tasks must run as root.",
                        [nameof(RunAsUser)]);
                }

                if (!UpdatePackageLists && !UpgradeInstalledPackages && !RemoveUnusedPackages)
                {
                    yield return new ValidationResult(
                        "Pick at least one update action.",
                        [nameof(UpdatePackageLists), nameof(UpgradeInstalledPackages), nameof(RemoveUnusedPackages)]);
                }

                break;
        }
    }

    private IEnumerable<ValidationResult> ValidateSelectionFilters()
    {
        if (AgeFilterMode == ScheduledTaskAgeFilterMode.Any)
        {
            yield break;
        }

        if (!AgeFilterValue.HasValue || AgeFilterValue.Value <= 0)
        {
            yield return new ValidationResult(
                "Enter a positive age value for the selected age rule.",
                [nameof(AgeFilterValue)]);
        }
    }

    private IEnumerable<ValidationResult> ValidateHourAndMinute()
    {
        foreach (var result in ValidateHour(nameof(Hour)))
        {
            yield return result;
        }

        foreach (var result in ValidateMinute(nameof(Minute)))
        {
            yield return result;
        }
    }

    private IEnumerable<ValidationResult> ValidateHour(string memberName)
    {
        if (!IsRangedInteger(Hour, 0, 23))
        {
            yield return new ValidationResult("Hour must be between 0 and 23.", [memberName]);
        }
    }

    private IEnumerable<ValidationResult> ValidateMinute(string memberName)
    {
        if (!IsRangedInteger(Minute, 0, 59))
        {
            yield return new ValidationResult("Minute must be between 0 and 59.", [memberName]);
        }
    }

    private static bool IsRangedInteger(int? value, int minimum, int maximum)
    {
        return value.HasValue && value.Value >= minimum && value.Value <= maximum;
    }

    private static bool TryParseWeekdays(string value, out int[] days)
    {
        days = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => int.TryParse(item, out var day) ? day : -1)
            .Where(day => day is >= 0 and <= 6)
            .Distinct()
            .OrderBy(day => day)
            .ToArray();

        return days.Length > 0;
    }

    // The shared cron parser checks field values. For maintenance, require literal five-field
    // cron (no startup nicknames) and restrict steps to wildcards and ranges.
    private static bool IsNumericUpdateCron(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 ||
            value.Any(c => !char.IsAsciiDigit(c) && !" */,-".Contains(c))) return false;
        foreach (var field in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        foreach (var part in field.Split(','))
        {
            if (part.Length == 0) return false;
            if (part.Contains('/') && !part.StartsWith("*/", StringComparison.Ordinal) && !part.Contains('-')) return false;
        }
        return true;
    }

    private static bool LooksLikeCronExpression(string value) =>
        LinuxMadeSane.Application.Services.ScheduledTaskNextRunCalculator.IsValidCron(value);

    private static bool ContainsLineBreak(string value) =>
        value.Contains('\n') || value.Contains('\r');
}

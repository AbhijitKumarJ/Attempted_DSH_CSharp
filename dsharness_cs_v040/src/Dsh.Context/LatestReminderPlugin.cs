using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Llm.Core;

namespace Dsh.Context;

public sealed record LatestReminderConfig(string? Language = null, string? TimeZone = null);

/// <summary>
/// 8-language reminder formatter ported verbatim from <c>@deepseek-ai/dsh-latest-reminder</c>.
/// Works cleanly under <c>InvariantGlobalization=true</c>.
/// </summary>
public static class LatestReminderFormatter
{
    public const string Platform = "Web";

    private sealed record Vocabulary(string LanguageName, IReadOnlyDictionary<DayOfWeek, string> Weekdays);

    private static readonly IReadOnlyDictionary<string, Vocabulary> Vocabularies =
        new Dictionary<string, Vocabulary>(StringComparer.OrdinalIgnoreCase)
        {
            ["zh"] = new("中文", Week("星期一", "星期二", "星期三", "星期四", "星期五", "星期六", "星期日")),
            ["en"] = new("English", Week("Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday")),
            ["ja"] = new("日本語", Week("月曜日", "火曜日", "水曜日", "木曜日", "金曜日", "土曜日", "日曜日")),
            ["es"] = new("español", Week("Lunes", "Martes", "Miércoles", "Jueves", "Viernes", "Sábado", "Domingo")),
            ["fr"] = new("français", Week("Lundi", "Mardi", "Mercredi", "Jeudi", "Vendredi", "Samedi", "Dimanche")),
            ["de"] = new("Deutsch", Week("Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag", "Sonntag")),
            ["ru"] = new("русский", Week("Понедельник", "Вторник", "Среда", "Четверг", "Пятница", "Суббота", "Воскресенье")),
            ["pt"] = new("português", Week("Segunda-feira", "Terça-feira", "Quarta-feira", "Quinta-feira", "Sexta-feira", "Sábado", "Domingo")),
        };

    public static IReadOnlyCollection<string> SupportedLanguages { get; } = Vocabularies.Keys.ToArray();

    public static string ResolveLanguage(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale))
            return "en";

        var dash = locale.IndexOfAny(['-', '_']);
        var subtag = dash > 0 ? locale[..dash] : locale;
        return Vocabularies.ContainsKey(subtag) ? subtag.ToLowerInvariant() : "en";
    }

    public static string Render(DateTimeOffset instant, string timeZoneId, string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var local = TimeZoneInfo.ConvertTime(instant, tz);
        var resolvedLang = ResolveLanguage(language);
        var vocab = Vocabularies[resolvedLang];
        return $"{local.Year:D4}-{local.Month:D2}-{local.Day:D2},{vocab.Weekdays[local.DayOfWeek]},,{Platform},{vocab.LanguageName}";
    }

    private static Dictionary<DayOfWeek, string> Week(
        string monday, string tuesday, string wednesday, string thursday, string friday, string saturday, string sunday) =>
        new()
        {
            [DayOfWeek.Monday] = monday,
            [DayOfWeek.Tuesday] = tuesday,
            [DayOfWeek.Wednesday] = wednesday,
            [DayOfWeek.Thursday] = thursday,
            [DayOfWeek.Friday] = friday,
            [DayOfWeek.Saturday] = saturday,
            [DayOfWeek.Sunday] = sunday,
        };
}

/// <summary>
/// Opt-in durable per-turn user metadata reminder plugin ported from <c>@deepseek-ai/dsh-latest-reminder</c>.
/// </summary>
public sealed class LatestReminderPlugin : IPlugin
{
    public const string InvalidConfigCode = "LATEST_REMINDER_INVALID_CONFIG";

    public string Name => "@deepseek-ai/dsh-latest-reminder";

    public static void ValidateTimeZone(string timeZoneId)
    {
        try
        {
            _ = LatestReminderFormatter.Render(DateTimeOffset.UnixEpoch, timeZoneId, "en");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw new HarnessException(
                $"latest-reminder: invalid IANA timeZone \"{timeZoneId}\"",
                InvalidConfigCode,
                ex);
        }
    }

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var language = LatestReminderFormatter.ResolveLanguage(
            cfg.Language ?? System.Globalization.CultureInfo.CurrentUICulture.Name);
        var timeZoneId = cfg.TimeZone ?? TimeZoneInfo.Local.Id;
        ValidateTimeZone(timeZoneId);

        ctx.On<PreStepPayload, PreStepDecision>(
            AgentKeys.PreStep,
            async (payload, next) =>
            {
                var decision = await next().ConfigureAwait(false);
                if (decision is not PreStepDecision.Enter enter || payload.CancellationToken.IsCancellationRequested)
                    return decision;

                var hasUserMessage = false;
                for (var i = enter.Messages.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(enter.Messages[i].Source.Kind, "user", StringComparison.Ordinal))
                    {
                        hasUserMessage = true;
                        break;
                    }
                }

                if (!hasUserMessage)
                    return decision;

                var line = LatestReminderFormatter.Render(DateTimeOffset.UtcNow, timeZoneId, language);
                var reminder = new UserMessage(
                    Id: $"latest-reminder-{Guid.NewGuid():N}",
                    Content: [new TextBlock($"<system-reminder>\n{line}\n</system-reminder>")],
                    Source: new UserMessageSource("latest-reminder", line));

                var messages = new List<UserMessage>(enter.Messages.Count + 1);
                messages.AddRange(enter.Messages);
                messages.Add(reminder);
                return enter with { Messages = messages };
            });

        return ValueTask.CompletedTask;
    }

    private static LatestReminderConfig ParseConfig(object? config)
    {
        if (config is LatestReminderConfig typed)
            return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new LatestReminderConfig();

        return new LatestReminderConfig(
            Language: map.TryGetValue("language", out var l) ? l as string : null,
            TimeZone: map.TryGetValue("timeZone", out var tz) ? tz as string : null);
    }
}

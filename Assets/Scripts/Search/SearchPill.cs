using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

/// <summary>Which search filter a pill stands for.</summary>
public enum SearchPillKind
{
    Query,
    MediaType,
    Favourite,
    DateRange,
    City,
    Country,
    Person,
    UnmatchedPerson
}

/// <summary>
/// One pill shown above the window: a readable summary of one filter that
/// was actually used in the search. Built from the SearchIntent, never from
/// free text the LLM writes, so the pills always match the real request.
/// </summary>
public sealed class SearchPill
{
    /// <summary>Which filter this pill removes when its X is pressed.</summary>
    public SearchPillKind Kind { get; }

    /// <summary>Short dim prefix, such as "Person". May be null.</summary>
    public string Caption { get; }

    /// <summary>Main pill text, such as "Sarah".</summary>
    public string Text { get; }

    /// <summary>Raw value used when removing (the person's name).</summary>
    public string Value { get; }

    /// <summary>True for a filter that could not be applied.</summary>
    public bool IsWarning => Kind == SearchPillKind.UnmatchedPerson;

    public SearchPill(SearchPillKind kind, string caption, string text, string value = null)
    {
        Kind = kind;
        Caption = caption;
        Text = text ?? string.Empty;
        Value = value;
    }
}

/// <summary>Turns a SearchIntent into pills.</summary>
public static class SearchPillBuilder
{
    // The UI font has a fixed ASCII + Cyrillic atlas, so labels stay ASCII:
    // no emoji, en dashes or multiplication signs.
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static List<SearchPill> Build(SearchIntent intent, IEnumerable<string> unmatchedPersonNames)
    {
        var pills = new List<SearchPill>();
        if (intent == null)
            return pills;

        if (!IsBlank(intent.query))
            pills.Add(new SearchPill(SearchPillKind.Query, null, "\"" + intent.query.Trim() + "\""));

        string type = intent.type?.Trim().ToUpperInvariant();
        if (type == "IMAGE")
            pills.Add(new SearchPill(SearchPillKind.MediaType, null, "Photos"));
        else if (type == "VIDEO")
            pills.Add(new SearchPill(SearchPillKind.MediaType, null, "Videos"));
        else if (!IsBlank(type))
            pills.Add(new SearchPill(SearchPillKind.MediaType, "Type", intent.type.Trim()));

        if (intent.hasIsFavorite)
            pills.Add(new SearchPill(SearchPillKind.Favourite, null,
                intent.isFavorite ? "Favourites" : "Not favourites"));

        string dates = FormatDateRange(intent.takenAfter, intent.takenBefore);
        if (dates != null)
            pills.Add(new SearchPill(SearchPillKind.DateRange, "Date", dates));

        if (!IsBlank(intent.city))
            pills.Add(new SearchPill(SearchPillKind.City, "Place", intent.city.Trim()));
        if (!IsBlank(intent.country))
            pills.Add(new SearchPill(SearchPillKind.Country, "Place", intent.country.Trim()));

        var unmatched = new HashSet<string>(
            (unmatchedPersonNames ?? Enumerable.Empty<string>())
                .Where(n => !IsBlank(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (intent.personNames != null)
        {
            foreach (string raw in intent.personNames)
            {
                string name = raw?.Trim();
                if (IsBlank(name) || !seen.Add(name))
                    continue;

                pills.Add(unmatched.Contains(name)
                    ? new SearchPill(SearchPillKind.UnmatchedPerson, "Person", name, name)
                    : new SearchPill(SearchPillKind.Person, "Person", name, name));
            }
        }

        return pills;
    }

    /// <summary>
    /// Formats inclusive YYYY-MM-DD bounds, for example "Jan 2026",
    /// "2025", "1 Jun - 31 Aug 2026", "From 3 Mar 2026". Returns null when
    /// neither bound is set.
    /// </summary>
    public static string FormatDateRange(string after, string before)
    {
        bool hasA = TryParseDay(after, out DateTime a);
        bool hasB = TryParseDay(before, out DateTime b);

        if (!hasA && !hasB)
        {
            if (IsBlank(after) && IsBlank(before))
                return null;
            // Unparseable but present: show what was sent rather than hide it.
            return ((after ?? string.Empty).Trim() + " - " + (before ?? string.Empty).Trim()).Trim(' ', '-');
        }

        if (hasA && hasB)
        {
            if (b < a)
            {
                DateTime t = a; a = b; b = t;
            }

            if (a == b)
                return Day(a);

            bool wholeMonths = a.Day == 1 && b.Day == DateTime.DaysInMonth(b.Year, b.Month);
            if (wholeMonths)
            {
                bool wholeYears = a.Month == 1 && b.Month == 12;
                if (wholeYears)
                    return a.Year == b.Year ? a.Year.ToString(En) : a.Year.ToString(En) + " - " + b.Year.ToString(En);
                if (a.Year == b.Year && a.Month == b.Month)
                    return a.ToString("MMM yyyy", En);
                if (a.Year == b.Year)
                    return a.ToString("MMM", En) + " - " + b.ToString("MMM yyyy", En);
                return a.ToString("MMM yyyy", En) + " - " + b.ToString("MMM yyyy", En);
            }

            if (a.Year == b.Year)
                return a.ToString("d MMM", En) + " - " + Day(b);
            return Day(a) + " - " + Day(b);
        }

        return hasA ? "From " + Day(a) : "Until " + Day(b);
    }

    private static string Day(DateTime d) => d.ToString("d MMM yyyy", En);

    private static bool TryParseDay(string value, out DateTime day)
    {
        day = default(DateTime);
        if (IsBlank(value))
            return false;
        string v = value.Trim();
        if (v.Length > 10)
            v = v.Substring(0, 10);
        return DateTime.TryParseExact(v, "yyyy-MM-dd", En, DateTimeStyles.None, out day);
    }

    internal static bool IsBlank(string s) => string.IsNullOrWhiteSpace(s);
}

/// <summary>Removes the filter behind a pill from a copy of an intent.</summary>
public static class SearchIntentEditor
{
    public static SearchIntent Clone(SearchIntent source)
    {
        return source == null ? null : JsonUtility.FromJson<SearchIntent>(JsonUtility.ToJson(source));
    }

    /// <summary>
    /// Returns a new intent without the filter the pill stands for. The
    /// source intent is not changed. searchMode is recalculated, because
    /// removing the visual query turns a smart search into a metadata one.
    /// </summary>
    public static SearchIntent Without(SearchIntent source, SearchPill pill)
    {
        SearchIntent next = Clone(source) ?? new SearchIntent { action = "search_photos" };
        if (pill == null)
            return next;

        switch (pill.Kind)
        {
            case SearchPillKind.Query:
                next.query = string.Empty;
                break;
            case SearchPillKind.MediaType:
                next.type = string.Empty;
                break;
            case SearchPillKind.Favourite:
                next.hasIsFavorite = false;
                next.isFavorite = false;
                break;
            case SearchPillKind.DateRange:
                next.takenAfter = string.Empty;
                next.takenBefore = string.Empty;
                break;
            case SearchPillKind.City:
                next.city = string.Empty;
                break;
            case SearchPillKind.Country:
                next.country = string.Empty;
                break;
            case SearchPillKind.Person:
            case SearchPillKind.UnmatchedPerson:
                next.personNames = (next.personNames ?? new string[0])
                    .Where(n => !string.Equals(n?.Trim(), pill.Value?.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                break;
        }

        next.query = next.query?.Trim() ?? string.Empty;
        next.searchMode = SearchPillBuilder.IsBlank(next.query) ? ImmichSearchModes.Metadata : ImmichSearchModes.Smart;
        return next;
    }
}

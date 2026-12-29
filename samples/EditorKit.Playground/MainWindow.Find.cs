using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using EditorKit.Avalonia;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private CodeEditor? searchView;
    private TextSnapshot? searched;
    private CancellationTokenSource? pending;
    private Task searchTask = Task.CompletedTask;
    private bool matchCase;
    private bool wholeWord;
    private bool pattern;
    private string? searchError;

    private void ConfigureFindBar()
    {
        FindButton.Click += (_, _) =>
        {
            if (FindBar.IsVisible) CloseSearch();
            else OpenSearch(false);
        };
        CloseFindButton.Click += (_, _) => CloseSearch();
        CaseButton.Click += (_, _) =>
        {
            matchCase = !matchCase;
            CaseButton.Classes.Set("current", matchCase);
            QueueSearch(select: true);
        };
        PatternButton.Click += (_, _) =>
        {
            pattern = !pattern;
            PatternButton.Classes.Set("current", pattern);
            QueueSearch(select: true);
        };
        WordButton.Click += (_, _) =>
        {
            wholeWord = !wholeWord;
            WordButton.Classes.Set("current", wholeWord);
            QueueSearch(select: true);
        };
        FindBox.TextChanged += (_, _) => QueueSearch(select: true);
        ReplaceBox.TextChanged += (_, _) => RefreshFindBar();
        SelectMatchesButton.Click += (_, _) => SelectSearchResults();
        PreviousButton.Click += (_, _) => NextMatch(backwards: true);
        NextButton.Click += (_, _) => NextMatch();
        ReplaceButton.Click += (_, _) => ReplaceMatches(all: false);
        ReplaceAllButton.Click += (_, _) => ReplaceMatches(all: true);
        Closed += (_, _) => CancelSearch();
        AddHandler(KeyDownEvent, OnFindKey, RoutingStrategies.Tunnel);
    }

    private void OnFindKey(object? sender, KeyEventArgs e)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var replace = OperatingSystem.IsMacOS()
            ? e.Key == Key.F && e.KeyModifiers == (command | KeyModifiers.Alt)
            : e.Key == Key.H && e.KeyModifiers == command;
        bool reverse = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (replace || e.Key == Key.F && e.KeyModifiers == command)
            OpenSearch(replace);
        else if (!FindBar.IsVisible) return;
        else if (e.Key == Key.L && e.KeyModifiers == (command | KeyModifiers.Shift)) SelectSearchResults();
        else if (e.Key == Key.Escape && !active.IsCompletionOpen && !active.IsHoverOpen && !active.IsQuickFixOpen) CloseSearch();
        else if (e.Key == Key.Enter && ReplaceBox.IsFocused) ReplaceMatches(all: false);
        else if (e.Key == Key.F3 || e.Key == Key.Enter && FindBox.IsFocused ||
                 e.Key == Key.G && (e.KeyModifiers & ~KeyModifiers.Shift) == command)
            NextMatch(reverse);
        else return;
        e.Handled = true;
    }

    private void OpenSearch(bool replace)
    {
        FindBar.IsVisible = true;
        FindButton.Classes.Set("current", true);
        if (active.Anchor.Line == active.Caret.Line && Math.Abs(active.Anchor.Column - active.Caret.Column) is > 0 and <= 256)
            FindBox.Text = active.SelectedText;
        QueueSearch(select: true);
        var target = replace && !active.IsReadOnly ? ReplaceBox : FindBox;
        target.Focus();
        target.SelectAll();
    }

    private void CancelSearch()
    {
        pending?.Cancel();
        pending = null;
        if (searchView is not null) searchView.Matches = null;
        searchView = null;
        searched = null;
        searchError = null;
    }

    private void CloseSearch()
    {
        FindBar.IsVisible = false;
        FindButton.Classes.Set("current", false);
        CancelSearch();
        active.Focus();
    }

    private void QueueSearch(bool select)
    {
        if (!FindBar.IsVisible || active.Document is null) return;
        CancelSearch();
        searchView = active;
        searched = active.Document.Snapshot;
        string query = FindBox.Text ?? "";
        if (query.Length > 0)
        {
            pending = new();
            searchTask = SearchAsync(active, searched, query, matchCase, wholeWord, select, pending);
        }
        RefreshFindBar();
    }

    private async Task SearchAsync(CodeEditor view, TextSnapshot basis, string query, bool exact, bool word,
        bool select, CancellationTokenSource request)
    {
        var token = request.Token;
        bool regex = pattern;
        try
        {
            await Task.Delay(90, token);
            var results = await Task.Run(() => regex
                ? SearchResults.FindPattern(basis, query, exact, word, token)
                : SearchResults.Find(basis, query, exact, word, token), token);
            if (request != pending || view != active || basis != view.Document?.Snapshot) return;
            pending = null;
            view.Matches = results;
            if (select && results.Count > 0) NextMatch(includeCurrent: true);
            RefreshFindBar();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (regex && error is ArgumentException or NotSupportedException or
            InvalidOperationException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            if (request != pending || view != active || basis != view.Document?.Snapshot) return;
            pending = null;
            searchError = error switch
            {
                ArgumentOutOfRangeException or InvalidOperationException => "Search limit",
                System.Text.RegularExpressions.RegexMatchTimeoutException => "Timed out",
                _ => "Invalid pattern"
            };
            RefreshFindBar();
        }
        finally
        {
            if (pending == request) pending = null;
            request.Dispose();
        }
    }

    private int CurrentMatch(SearchResults matches)
    {
        var start = active.Anchor.CompareTo(active.Caret) < 0 ? active.Anchor : active.Caret;
        int index = matches.FirstAtOrAfter(matches.Snapshot.GetOffset(start));
        if (index == matches.Count) return -1;
        var range = matches[index];
        return range.Start == start && (active.Anchor == range.End || active.Caret == range.End) ? index : -1;
    }

    private void NextMatch(bool backwards = false, bool includeCurrent = false)
    {
        if (active.Matches is not { Count: > 0 } results) return;
        int currentIndex = CurrentMatch(results);
        var start = active.Anchor.CompareTo(active.Caret) < 0 ? active.Anchor : active.Caret;
        int index = currentIndex < 0
            ? results.FirstAtOrAfter(results.Snapshot.GetOffset(start)) - (backwards ? 1 : 0)
            : currentIndex + (includeCurrent ? 0 : backwards ? -1 : 1);
        active.SelectMatch((index + results.Count) % results.Count);
    }

    private void SelectSearchResults()
    {
        if (active.SelectAllMatches()) CloseSearch();
    }

    private void ReplaceMatches(bool all)
    {
        var doc = active.Document;
        string text = ReplaceBox.Text ?? "";
        if (doc is null || doc.IsReadOnly || active.Matches is not { Count: > 0 } results ||
            results.Snapshot != doc.Snapshot || !results.FitsHistory(text, all)) return;
        if (all)
        {
            results.ReplaceAll(doc, text);
            return;
        }
        int index = CurrentMatch(results);
        if (index < 0) { NextMatch(); return; }
        var change = results.Replace(doc, index, text);
        if (change is null) NextMatch();
        else
        {
            active.Select(change.NewEnd, change.NewEnd);
            QueueSearch(select: true);
        }
    }

    private void RefreshFindBar()
    {
        if (!FindBar.IsVisible || active.Document is null) return;
        if (searchView != active || searched != active.Document.Snapshot)
        {
            QueueSearch(select: false);
            return;
        }

        FindBox.PlaceholderText = active == ViewA ? "Find in A" : "Find in B";
        ReplaceBox.IsEnabled = !active.IsReadOnly;
        ReplaceBox.PlaceholderText = active.IsReadOnly ? "Read only" : "Replace";
        var results = active.Matches;
        bool found = results is { Count: > 0 };
        var text = ReplaceBox.Text ?? "";
        SelectMatchesButton.IsEnabled = found && results!.Count <= EditorSession.MaximumSelections;
        PreviousButton.IsEnabled = NextButton.IsEnabled = found;
        ReplaceButton.IsEnabled = found && !active.IsReadOnly && results!.FitsHistory(text, all: false);
        ReplaceAllButton.IsEnabled = found && !active.IsReadOnly && results!.FitsHistory(text, all: true);
        int currentIndex = found ? CurrentMatch(results!) : -1;
        MatchCount.Text = pending is not null ? "Searching..."
            : results is null ? searchError ?? "" : !found ? "No matches"
            : !active.IsReadOnly && !ReplaceAllButton.IsEnabled ? "Undo limit"
            : currentIndex < 0 ? $"{results.Count:N0} matches"
            : $"{currentIndex + 1:N0} / {results.Count:N0}";
    }
}

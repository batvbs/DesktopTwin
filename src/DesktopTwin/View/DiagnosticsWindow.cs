using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopTwin.Services;
using Wpf.Ui.Controls;

using TextBlock = System.Windows.Controls.TextBlock;
using DesktopTwin.Localization;

namespace DesktopTwin.View;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The Closed handler disposes the refresh operation and removes event subscriptions.")]
internal sealed class DiagnosticsWindow : FluentWindow
{
    private static readonly Color WarningColor = Color.FromRgb(0xFF, 0xC8, 0x3D);
    private static readonly Color NoticeColor = Color.FromRgb(0x60, 0xB9, 0xF4);
    private static readonly Color ResolvedColor = Color.FromRgb(0x4C, 0xD0, 0x7D);
    private static readonly Color InactiveColor = Color.FromRgb(0x9A, 0x9A, 0x9A);

    private readonly StackPanel _warningSection;
    private readonly StackPanel _noticeSection;
    private readonly StackPanel _resolvedSection;

    private readonly StackPanel _inactiveSection;

    private readonly bool _showAll;

    private bool _credentialHint;

    private IReadOnlyList<ChildSessionEnvironmentCheck.Issue> _lastIssues = [];

    private readonly StackPanel _startupBanner;
    private readonly TextBlock _statusText;
    private readonly AsyncSnapshotRefresh<DiagnosticSnapshot> _refresh;
    private bool _invalidateScan;

    private readonly DiagnosticIssueHistory _history = new();

    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);

    private string? _renderedSignature;

    private bool _fixInProgress;
    private bool _closed;

    public DiagnosticsWindow()
        : this(showAll: false)
    {
    }

    public DiagnosticsWindow(bool showAll, bool startupFailure = false, bool credentialHint = false)
    {
        _showAll = showAll;
        _credentialHint = credentialHint;

        Title = Locale.Get("Diag.Title");
        Width = 760;
        Height = 640;
        MinWidth = 560;
        MinHeight = 420;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Dialogs.AttachOwner(this);

        _warningSection = CreateSection();
        _noticeSection = CreateSection();
        _resolvedSection = CreateSection();
        _inactiveSection = CreateSection();

        _startupBanner = new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 12),
            Visibility = startupFailure ? Visibility.Visible : Visibility.Collapsed
        };
        _startupBanner.Children.Add(new TextBlock
        {
            Text = Locale.Get("Diag.StartupFailed.Title"),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(WarningColor),
            TextWrapping = TextWrapping.Wrap
        });

        _statusText = new TextBlock
        {
            Text = Locale.Get("Diag.Checking"),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        };

        Content = BuildLayout();

        _refresh = new AsyncSnapshotRefresh<DiagnosticSnapshot>(CollectSnapshotAsync,
            ApplySnapshot, exception =>
                _statusText.Text = Locale.Format("Diag.Status.CheckFailed", exception.GetBaseException().Message));
        ChildSessionEnvironmentCheck.TermsrvVerificationCompleted += OnVerificationCompleted;
        Loaded += (_, _) => Refresh();
        Activated += (_, _) => Refresh();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };

        Closed += (_, _) =>
        {
            _closed = true;
            _refresh.Dispose();
            ChildSessionEnvironmentCheck.TermsrvVerificationCompleted -= OnVerificationCompleted;
        };
    }

    internal void RefreshNow() => Refresh();

    internal void MarkStartupFailure()
    {
        _startupBanner.Visibility = Visibility.Visible;
        Activate();
    }

    internal void SetCredentialHint(bool value)
    {
        if (_credentialHint == value)
        {
            return;
        }

        _credentialHint = value;
        Refresh();
    }

    internal event EventHandler? PasswordSetupRequested;

    private Grid BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(_startupBanner);
        header.Children.Add(new TextBlock
        {
            Text = Locale.Get("Diag.Intro"),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        });
        header.Children.Add(new TextBlock
        {
            Text = _showAll ? Locale.Get("Diag.ShowAll.Hint") : Locale.Get("Diag.Hint"),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.6,
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0)
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var sections = new StackPanel();
        sections.Children.Add(BuildSectionHeader(Locale.Get("Diag.Section.Warning"), WarningColor));
        sections.Children.Add(_warningSection);
        sections.Children.Add(BuildSectionHeader(Locale.Get("Diag.Section.Notice"), NoticeColor));
        sections.Children.Add(_noticeSection);
        sections.Children.Add(BuildSectionHeader(Locale.Get("Diag.Section.Resolved"), ResolvedColor));
        sections.Children.Add(_resolvedSection);

        if (_showAll)
        {
            sections.Children.Add(BuildSectionHeader(Locale.Get("Diag.Section.Inactive"), InactiveColor));
            sections.Children.Add(_inactiveSection);
        }

        scroll.Content = sections;

        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = BuildFooter();
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        return root;
    }

    private Grid BuildFooter()
    {
        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_statusText, 0);
        footer.Children.Add(_statusText);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var closeButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Common.Close"),
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        closeButton.Click += (_, _) => Close();

        var refreshButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Diag.Button.Recheck"),
            MinWidth = 92,
            Margin = new Thickness(0, 0, 8, 0)
        };
        refreshButton.Click += (_, _) =>
        {
            _invalidateScan = true;
            Refresh();
        };

        var restartButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Diag.Button.Reboot"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 92
        };
        restartButton.Click += async (_, _) => await RestartComputerAsync();

        var feedbackButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Diag.Button.Feedback"),
            MinWidth = 92,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = Locale.Get("Diag.Button.Feedback.ToolTip")
        };
        feedbackButton.Click += (_, _) => OpenFeedbackPage();

        buttons.Children.Add(closeButton);
        buttons.Children.Add(refreshButton);
        buttons.Children.Add(feedbackButton);
        buttons.Children.Add(restartButton);

        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);

        return footer;
    }

    private static TextBlock BuildSectionHeader(string title, Color color) => new()
    {
        Text = title,
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(color),
        Margin = new Thickness(0, 12, 0, 6)
    };

    private static StackPanel CreateSection() => new();

    private void Refresh()
    {
        if (!_closed && !_fixInProgress) _ = _refresh.RequestAsync();
    }

    private Task<DiagnosticSnapshot> CollectSnapshotAsync()
    {
        var credentialHint = _credentialHint;
        var invalidate = _invalidateScan;
        _invalidateScan = false;
        return Task.Run(() =>
        {
            if (invalidate)
            {
                ChildSessionEnvironmentCheck.InvalidateScanCache();
                ChildSessionEnvironmentCheck.RequestTermsrvVerification();
            }
            var issues = _showAll
                ? ChildSessionEnvironmentCheck.CollectAll(credentialHint)
                : ChildSessionEnvironmentCheck.Collect(credentialHint);
            var state = ChildSessionEnvironmentCheck.GetTermsrvState();
            return new DiagnosticSnapshot(issues,
                ChildSessionEnvironmentCheck.IsTermsrvVerifying,
                state.Exists && state.Verified && state.Intact);
        });
    }

    private void OnVerificationCompleted(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted)
            _ = Dispatcher.BeginInvoke(new Action(Refresh));
    }

    private sealed record DiagnosticSnapshot(
        IReadOnlyList<ChildSessionEnvironmentCheck.Issue> Issues,
        bool TermsrvPending, bool TermsrvConclusive);

    private void ApplySnapshot(DiagnosticSnapshot snapshot)
    {
        if (_closed || _fixInProgress) return;
        var issues = snapshot.Issues;

        _lastIssues = issues;
        _history.Update(issues, snapshot.TermsrvConclusive && !snapshot.TermsrvPending);

        var warningCount = 0;
        var noticeCount = 0;
        var inactiveCount = 0;

        foreach (var issue in issues)
        {
            switch (issue.IssueSeverity)
            {
                case ChildSessionEnvironmentCheck.Severity.Warning:
                    warningCount++;
                    break;

                case ChildSessionEnvironmentCheck.Severity.Inactive:
                    inactiveCount++;
                    break;

                default:
                    noticeCount++;
                    break;
            }
        }

        var signature = BuildRenderSignature(issues);
        if (signature == _renderedSignature)
        {
            UpdateStatus(warningCount, noticeCount, inactiveCount);
            return;
        }

        _renderedSignature = signature;

        _warningSection.Children.Clear();
        _noticeSection.Children.Clear();
        _resolvedSection.Children.Clear();
        _inactiveSection.Children.Clear();

        foreach (var issue in issues)
        {
            switch (issue.IssueSeverity)
            {
                case ChildSessionEnvironmentCheck.Severity.Warning:
                    _warningSection.Children.Add(BuildRow(issue, isResolved: false));
                    break;

                case ChildSessionEnvironmentCheck.Severity.Inactive:
                    _inactiveSection.Children.Add(BuildRow(issue, isResolved: false));
                    break;

                default:
                    _noticeSection.Children.Add(BuildRow(issue, isResolved: false));
                    break;
            }
        }

        if (warningCount == 0)
        {
            _warningSection.Children.Add(BuildPlaceholder(Locale.Get("Diag.Empty.Warning")));
        }

        if (noticeCount == 0)
        {
            _noticeSection.Children.Add(BuildPlaceholder(Locale.Get("Diag.Empty.Notice")));
        }

        foreach (var id in _history.ResolvedIds)
        {
            _resolvedSection.Children.Add(BuildResolvedRow(_history.GetTitle(id)));
        }

        if (_history.ResolvedIds.Count == 0)
        {
            _resolvedSection.Children.Add(BuildPlaceholder(Locale.Get("Diag.Empty.Resolved")));
        }

        if (_showAll && inactiveCount == 0)
        {
            _inactiveSection.Children.Add(BuildPlaceholder(Locale.Get("Diag.Empty.Inactive")));
        }

        UpdateStatus(warningCount, noticeCount, inactiveCount);
    }

    private void UpdateStatus(int warningCount, int noticeCount, int inactiveCount)
    {
        if (_fixInProgress)
        {
            return;
        }

        _statusText.Text = _showAll
            ? Locale.Format("Diag.Status.SummaryAll", warningCount + noticeCount, inactiveCount)
            : warningCount == 0
                ? Locale.Get("Diag.Status.Clean")
                : Locale.Format("Diag.Status.Summary", warningCount, noticeCount);
    }

    private string BuildRenderSignature(IReadOnlyList<ChildSessionEnvironmentCheck.Issue> issues)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(_showAll ? '1' : '0');

        foreach (var issue in issues)
        {
            builder.Append('\u0001')
                .Append(issue.Id).Append('|')
                .Append((int)issue.IssueSeverity).Append('|')
                .Append(issue.CanAutoFix ? '1' : '0').Append('|')
                .Append(issue.Title).Append('|')
                .Append(issue.Summary).Append('|')
                .Append(issue.Detail);
        }

        var resolved = new List<string>(_history.ResolvedIds);
        resolved.Sort(StringComparer.Ordinal);
        foreach (var id in resolved)
        {
            builder.Append('\u0002')
                .Append(id).Append('|')
                .Append(_history.GetTitle(id));
        }

        return builder.ToString();
    }

    private static TextBlock BuildPlaceholder(string text) => new()
    {
        Text = text,
        Opacity = 0.5,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 2, 2, 6)
    };

    private Border BuildRow(ChildSessionEnvironmentCheck.Issue issue, bool isResolved)
    {
        var accent = issue.IssueSeverity == ChildSessionEnvironmentCheck.Severity.Warning
            ? WarningColor
            : NoticeColor;

        var detail = new TextBlock
        {
            Text = issue.Detail,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
            FontSize = 12.5,
            LineHeight = 19,
            Margin = new Thickness(0, 8, 0, 0),

            Visibility = _expanded.Contains(issue.Id) ? Visibility.Visible : Visibility.Collapsed
        };

        var textPanel = new StackPanel();
        textPanel.Children.Add(new TextBlock
        {
            Text = issue.Title,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        textPanel.Children.Add(new TextBlock
        {
            Text = issue.Summary,
            Opacity = 0.65,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });
        textPanel.Children.Add(detail);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(textPanel, 0);
        row.Children.Add(textPanel);

        if (issue.CanAutoFix && !isResolved)
        {
            var fixButton = new Wpf.Ui.Controls.Button
            {
                Content = issue.Id == "credential-rejected"
                    ? Locale.Get("Diag.Button.SetPassword")
                    : Locale.Get("Diag.Button.Fix"),
                Appearance = ControlAppearance.Primary,
                MinWidth = 72,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(12, 0, 0, 0)
            };
            fixButton.Click += async (_, _) => await RunFixAsync(issue, fixButton);
            Grid.SetColumn(fixButton, 1);
            row.Children.Add(fixButton);
        }

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x14, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 6),
            Child = row,
            Cursor = Cursors.Hand
        };

        border.MouseLeftButtonUp += (_, _) =>
        {
            if (detail.Visibility == Visibility.Visible)
            {
                detail.Visibility = Visibility.Collapsed;
                _expanded.Remove(issue.Id);
            }
            else
            {
                detail.Visibility = Visibility.Visible;
                _expanded.Add(issue.Id);
            }
        };

        return border;
    }

    private static Border BuildResolvedRow(string title)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock
        {
            Text = "✓",
            Foreground = new SolidColorBrush(ResolvedColor),
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 8, 0)
        });
        panel.Children.Add(new TextBlock
        {
            Text = title,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8
        });

        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x12, ResolvedColor.R, ResolvedColor.G, ResolvedColor.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, ResolvedColor.R, ResolvedColor.G, ResolvedColor.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = panel
        };
    }

    private async Task RunFixAsync(ChildSessionEnvironmentCheck.Issue issue, Wpf.Ui.Controls.Button button)
    {
        if (_fixInProgress)
        {
            return;
        }

        if (issue.Id == "credential-rejected")
        {
            _statusText.Text = Locale.Get("Diag.Status.PasswordSetup");
            PasswordSetupRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            Locale.Format("Diag.Confirm.Fix", issue.Title, BuildConfirmHint(issue.Id)),
            Locale.Get("Diag.Confirm.FixButton"));

        if (!confirmed)
        {
            return;
        }

        _fixInProgress = true;
        button.IsEnabled = false;
        _statusText.Text = Locale.Get("Diag.Status.Fixing");

        try
        {
            var result = await EnvironmentFixer.FixAsync(issue.Id, CancellationToken.None);
            _statusText.Text = result.Message;
            AppLog.Info($"诊断修复 {issue.Id}：{(result.Success ? "成功" : "失败")}，{result.Message}");
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            _statusText.Text = Locale.Format("Diag.Status.FixFailed", exception.GetBaseException().Message);
            AppLog.Warn($"诊断修复 {issue.Id} 抛出异常。", exception);
        }
        finally
        {
            _fixInProgress = false;
            if (!_closed)
            {
                button.IsEnabled = true;
                Refresh();
            }
        }
    }

    private static string BuildConfirmHint(string issueId) => issueId switch
    {
        "rdp-disabled" => Locale.Get("Diag.FixHint.RdpDisabled"),
        "rdp-wrapper" => Locale.Get("Diag.FixHint.RdpWrapper"),
        "termservice-disabled" => Locale.Get("Diag.FixHint.TermServiceDisabled"),
        "termservice-stopped" => Locale.Get("Diag.FixHint.TermServiceStopped"),
        "hello-only" => Locale.Get("Diag.FixHint.HelloOnly"),
        "termservice-dll-type" => Locale.Get("Diag.FixHint.DllType"),
        "termservice-key-broken" => Locale.Get("Diag.FixHint.ServiceKey"),
        "rdp-tool-persistence" => Locale.Get("Diag.FixHint.Persistence"),
        "rdp-security-downgraded" => Locale.Get("Diag.FixHint.RdpSecurity"),
        "termsrv-dll-tampered" => Locale.Get("Diag.FixHint.Termsrv"),
        _ => Locale.Get("Diag.FixHint.Default")
    };

    private async Task RestartComputerAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
            Locale.Get("Diag.Reboot.Message"),
            Locale.Get("Diag.Button.Reboot"),
            Locale.Get("Diag.Button.RebootNow"));

        if (!confirmed)
        {
            return;
        }

        var shutdown = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "shutdown.exe");

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = shutdown,
                Arguments = "/r /t 5 /c \"" + Locale.Get("Diag.Reboot.Comment") + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            _statusText.Text = Locale.Get("Diag.Status.RebootRequested");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException
                                              or IOException)
        {
            _statusText.Text = Locale.Format("Diag.Status.RebootFailed", exception.GetBaseException().Message);
        }
    }

    private void OpenFeedbackPage()
    {
        var copied = true;
        try
        {
            Clipboard.SetText(ChildSessionEnvironmentCheck.BuildDiagnosticSnapshot());
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.ExternalException
                                              or InvalidOperationException)
        {
            copied = false;
            AppLog.Warn("复制环境信息失败，继续打开反馈页面。", exception);
        }

        var title = $"[Bug] {BuildFeedbackTitle()}";

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = AppLinks.NewIssue(title),
                UseShellExecute = true
            });

            _statusText.Text = Locale.Get(copied
                ? "Diag.Status.FeedbackOpened"
                : "Diag.Status.FeedbackOpenedNoCopy");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException)
        {
            _statusText.Text = Locale.Format("Diag.Status.FeedbackFailed", AppLinks.Issues);
        }
    }

    private string BuildFeedbackTitle()
    {
        string? firstNotice = null;

        foreach (var issue in _lastIssues)
        {
            if (issue.IssueSeverity == ChildSessionEnvironmentCheck.Severity.Warning)
            {
                return issue.Title;
            }

            if (issue.IssueSeverity == ChildSessionEnvironmentCheck.Severity.Notice && firstNotice is null)
            {
                firstNotice = issue.Title;
            }
        }

        return firstNotice ?? Locale.Get("Diag.Feedback.DefaultTitle");
    }
}

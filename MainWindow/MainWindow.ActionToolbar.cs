using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    /// <summary>
    /// Bricht den laufenden CLI-Befehl ab, indem ein SIGINT (STRG+C / \x03) an das ConPTY-Terminal gesendet wird.
    /// </summary>
    private void BtnCancelCommand_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnCancelCommand_Click)} triggered.");
        var activeSession = GetActiveTerminalSession();
        if (activeSession != null)
        {
            SetTerminalWorkingState(activeSession.Id, false);
        }
        else if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            SetTerminalWorkingState(_activeTerminalId, false);
        }

        // Sende SIGINT (STRG+C) an das Terminal, wie in der agy-desktop-app (\x03)
        ActiveTerminal?.ConPTYTerm?.WriteToTerm("\x03");
    }

    private bool _isUpdatingTglAutoReflexion = false;

    private void TglAutoReflexion_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(TglAutoReflexion_Click)} triggered.");
        if (_isUpdatingTglAutoReflexion) return;
        var activeSession = GetActiveTerminalSession();
        if (activeSession != null)
        {
            bool isEnabled = UcPromptEditor?.TglAutoReflexion?.IsChecked == true;
            activeSession.IsAutoReflexionEnabled = isEnabled;
            TelemetryLogger.Log($"[AutoReflexion] Session {activeSession.Id} (convId: '{activeSession.ConversationId}') AutoReflexion toggled to {isEnabled}");
            if (!string.IsNullOrEmpty(activeSession.ConversationId))
            {
                SaveChatAutoReflexion(activeSession.ConversationId, isEnabled);
                AgyChatSession? chat = null;
                lock (_allMasterChats)
                {
                    chat = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, activeSession.ConversationId, StringComparison.OrdinalIgnoreCase));
                }
                chat ??= _chats.FirstOrDefault(c => string.Equals(c.Id, activeSession.ConversationId, StringComparison.OrdinalIgnoreCase));
                if (chat != null)
                {
                    chat.IsAutoReflexionEnabled = isEnabled;
                }
            }
        }
    }

    private void TglAutoReflexion_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(TglAutoReflexion_RightTapped)} triggered.");
        e.Handled = true;

        var (termProjName, termProjPath) = GetActiveTerminalProjectFocus();
        string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder();
        string? activeProjDir = null;
        if (!string.IsNullOrWhiteSpace(termProjPath) && Directory.Exists(termProjPath))
        {
            activeProjDir = termProjPath;
        }
        else
        {
            string currentProjPath = GetCurrentProjectPath();
            if (Directory.Exists(currentProjPath)) activeProjDir = currentProjPath;
        }

        bool isGlobal = string.IsNullOrEmpty(termProjName) || termProjName.Contains("Global", StringComparison.OrdinalIgnoreCase) || string.Equals(activeProjDir?.TrimEnd('\\', '/'), baseFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        if (isGlobal)
        {
            activeProjDir = null;
        }

        string projName = !isGlobal && !string.IsNullOrEmpty(termProjName)
            ? termProjName
            : (!isGlobal && !string.IsNullOrEmpty(activeProjDir) ? Path.GetFileName(activeProjDir.TrimEnd('\\', '/')) : "Projekt");

        var flyout = new MenuFlyout();

        var itemProject = new MenuFlyoutItem
        {
            Text = isGlobal
                ? "📄 Projekt-Ignorierliste (.reflectionignore) – kein Projekt aktiv"
                : $"📄 Projekt-Ignorierliste ({projName}/.reflectionignore) öffnen",
            IsEnabled = !isGlobal && !string.IsNullOrEmpty(activeProjDir)
        };
        itemProject.Click += (s, args) =>
        {
            try
            {
                if (string.IsNullOrEmpty(activeProjDir) || !Directory.Exists(activeProjDir))
                {
                    ShowNotice("Kein aktives Projekt", "Für globale Sessions ist keine projektbezogene .reflectionignore verfügbar. Nutze bitte die globale Ignorierliste.", InfoBarSeverity.Warning);
                    return;
                }

                string targetDir = activeProjDir;
                Helpers.AutoReflectionManager.EnsureProjectIgnoreFileExists(targetDir);
                string ignoreFile = Path.Combine(targetDir, ".reflectionignore");

                try
                {
                    Process.Start(new ProcessStartInfo(ignoreFile) { UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    Process.Start(new ProcessStartInfo("notepad.exe", $"\"{ignoreFile}\"") { UseShellExecute = false });
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[TglAutoReflexion_RightTapped] Open project ignore error: {ex.Message}");
                ShowNotice("Fehler beim Öffnen", $"Konnte .reflectionignore nicht öffnen: {ex.Message}", InfoBarSeverity.Error);
            }
        };
        flyout.Items.Add(itemProject);

        var itemGlobal = new MenuFlyoutItem
        {
            Text = "🌐 Globale Ignorierliste (reflection_ignore.json) öffnen"
        };
        itemGlobal.Click += (s, args) =>
        {
            try
            {
                Helpers.AutoReflectionManager.EnsureGlobalIgnoreFileExists();
                string globalPath = Helpers.AutoReflectionManager.GlobalIgnoreFilePath;

                try
                {
                    Process.Start(new ProcessStartInfo(globalPath) { UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    Process.Start(new ProcessStartInfo("notepad.exe", $"\"{globalPath}\"") { UseShellExecute = false });
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[TglAutoReflexion_RightTapped] Open global ignore error: {ex.Message}");
                ShowNotice("Fehler beim Öffnen", $"Konnte reflection_ignore.json nicht öffnen: {ex.Message}", InfoBarSeverity.Error);
            }
        };
        flyout.Items.Add(itemGlobal);

        FrameworkElement? anchor = sender as FrameworkElement ?? UcPromptEditor?.TglAutoReflexion;
        if (anchor != null)
        {
            flyout.ShowAt(anchor);
        }
    }

    private bool _isExecutingRewind = false;

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnUndo_Click)} triggered.");
        ShowUndoHistoryFlyout();
    }

    private async void BtnUndo_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnUndo_RightTapped)} (Quick 1-Click Undo) triggered.");
        await TriggerQuickUndoLastTurnAsync();
    }

    private async void BtnFlyoutQuickUndoLast_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnFlyoutQuickUndoLast_Click)} triggered.");
        try { UcPromptEditor?.FlyoutUndoHistory?.Hide(); } catch { }
        await TriggerQuickUndoLastTurnAsync();
    }

    private async Task TriggerQuickUndoLastTurnAsync()
    {
        var activeSession = GetActiveTerminalSession();
        var turns = Services.DatabaseService.TryGetRewindHistory(activeSession?.ConversationId);
        var latestValidTurn = turns.LastOrDefault(t => !t.IsCleared);

        if (latestValidTurn != null)
        {
            await ExecuteTerminalRewindAsync(latestValidTurn.StepsBackFromCurrent, latestValidTurn.FullPromptText, latestValidTurn.TurnNumber);
        }
        else
        {
            await ExecuteTerminalRewindAsync(1, null, 1);
        }
    }

    private void ShowUndoHistoryFlyout()
    {
        try
        {
            var flyout = UcPromptEditor?.FlyoutUndoHistory;
            var targetBtn = UcPromptEditor?.BtnUndo;
            if (flyout == null || targetBtn == null)
            {
                ActiveTerminal?.ConPTYTerm?.WriteToTerm("/undo\r");
                FocusTerminalAndSetUserPause();
                return;
            }

            if (flyout.IsOpen)
            {
                flyout.Hide();
                return;
            }

            PopulateUndoHistoryFlyout();
            flyout.ShouldConstrainToRootBounds = false;
            flyout.ShowAt(targetBtn, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight
            });
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ShowUndoHistoryFlyout] Error: {ex.Message}");
            ActiveTerminal?.ConPTYTerm?.WriteToTerm("/undo\r");
            FocusTerminalAndSetUserPause();
        }
    }

    private void PopulateUndoHistoryFlyout()
    {
        var listPanel = UcPromptEditor?.PnlUndoHistoryList;
        if (listPanel == null) return;

        listPanel.Children.Clear();

        var activeSession = GetActiveTerminalSession();
        var turns = Services.DatabaseService.TryGetRewindHistory(activeSession?.ConversationId);

        if (UcPromptEditor?.TxtUndoTurnCountBadge != null)
        {
            UcPromptEditor.TxtUndoTurnCountBadge.Text = turns.Count == 1 ? "1 Turn" : $"{turns.Count} Turns";
        }

        var latestValidTurn = turns.LastOrDefault(t => !t.IsCleared);
        if (UcPromptEditor?.TxtQuickUndoLastSubtitle != null)
        {
            UcPromptEditor.TxtQuickUndoLastSubtitle.Text = latestValidTurn != null
                ? $"Turn #{latestValidTurn.TurnNumber}: \"{latestValidTurn.PreviewText}\""
                : "Setzt den jüngsten Schritt im Terminal zurück (/undo)";
        }

        if (turns.Count == 0)
        {
            var emptyBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 30, 41, 59)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10)
            };

            var emptyStack = new StackPanel { Spacing = 6 };
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Noch keine gespeicherten Turns für diesen Tab in der SQLite-Historie gefunden.",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["AgyTextSecondary"],
                TextWrapping = TextWrapping.Wrap
            });

            var openTuiBtn = new Button
            {
                Content = "Interaktives /undo im Terminal öffnen",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                FontSize = 11.5,
                Background = (Brush)Application.Current.Resources["AgySurfaceSubtle"],
                BorderBrush = (Brush)Application.Current.Resources["AgyBorderFaint"],
                BorderThickness = new Thickness(1)
            };
            openTuiBtn.Click += (_, _) =>
            {
                try { UcPromptEditor?.FlyoutUndoHistory?.Hide(); } catch { }
                ActiveTerminal?.ConPTYTerm?.WriteToTerm("/undo\r");
                FocusTerminalAndSetUserPause();
            };
            emptyStack.Children.Add(openTuiBtn);

            emptyBorder.Child = emptyStack;
            listPanel.Children.Add(emptyBorder);
            return;
        }

        for (int i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            bool isLatest = (i == turns.Count - 1);

            var rowGrid = new Grid { ColumnSpacing = 8 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };

            var headerLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            headerLine.Children.Add(new TextBlock
            {
                Text = $"Turn #{turn.TurnNumber}",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = isLatest
                    ? new SolidColorBrush(Color.FromArgb(255, 129, 140, 248))
                    : (Brush)Application.Current.Resources["AgyTextPrimary"]
            });

            headerLine.Children.Add(new TextBlock
            {
                Text = $"· {FormatTurnTimestamp(turn.CreatedAtLocal)}",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["AgyTextMuted"],
                VerticalAlignment = VerticalAlignment.Center
            });

            if (isLatest)
            {
                headerLine.Children.Add(new TextBlock
                {
                    Text = "· Aktuellster Turn",
                    FontSize = 10.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Brush)Application.Current.Resources["AgyStatusSuccess"],
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            leftStack.Children.Add(headerLine);

            leftStack.Children.Add(new TextBlock
            {
                Text = turn.PreviewText,
                FontSize = 12,
                Foreground = turn.IsCleared
                    ? (Brush)Application.Current.Resources["AgyTextMuted"]
                    : (Brush)Application.Current.Resources["AgyTextSecondary"],
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });

            Grid.SetColumn(leftStack, 0);
            rowGrid.Children.Add(leftStack);

            var rightStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (turn.IsCleared)
            {
                rightStack.Children.Add(CreateUndoBadge("Komprimiert", Color.FromArgb(255, 30, 41, 59), Color.FromArgb(255, 71, 85, 105), Color.FromArgb(255, 148, 163, 184)));
            }
            else
            {
                if (turn.ModifiedFilesCount > 0)
                {
                    string fileText = turn.ModifiedFilesCount == 1 ? "1 Datei" : $"{turn.ModifiedFilesCount} Dateien";
                    rightStack.Children.Add(CreateUndoBadge(fileText, Color.FromArgb(40, 245, 158, 11), Color.FromArgb(140, 245, 158, 11), Color.FromArgb(255, 251, 191, 36)));
                }
                else if (turn.ToolCallsCount > 0)
                {
                    rightStack.Children.Add(CreateUndoBadge($"{turn.ToolCallsCount} Tools", Color.FromArgb(255, 15, 23, 42), Color.FromArgb(255, 51, 65, 85), Color.FromArgb(255, 148, 163, 184)));
                }

                rightStack.Children.Add(CreateUndoBadge("↩ Rollback", Color.FromArgb(35, 99, 102, 241), Color.FromArgb(140, 99, 102, 241), Color.FromArgb(255, 165, 180, 252)));
            }

            Grid.SetColumn(rightStack, 1);
            rowGrid.Children.Add(rightStack);

            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                IsEnabled = !turn.IsCleared,
                Background = isLatest
                    ? new SolidColorBrush(Color.FromArgb(28, 99, 102, 241))
                    : new SolidColorBrush(Color.FromArgb(255, 15, 23, 42)),
                BorderBrush = isLatest
                    ? new SolidColorBrush(Color.FromArgb(150, 99, 102, 241))
                    : new SolidColorBrush(Color.FromArgb(255, 30, 41, 59)),
                Content = rowGrid
            };

            ToolTipService.SetToolTip(rowBtn, turn.IsCleared
                ? "Dieser Turn wurde durch /compact bereinigt und kann nicht mehr zurückgesetzt werden."
                : $"Konversation, Git-Snapshots und Artefakte auf den Stand vor Turn #{turn.TurnNumber} zurücksetzen ({turn.StepsBackFromCurrent} Schritt(e) zurück).\nPrompt: {turn.PreviewText}");

            int capturedStepsBack = turn.StepsBackFromCurrent;
            string capturedPrompt = turn.FullPromptText;
            int capturedTurnNum = turn.TurnNumber;

            rowBtn.Click += async (_, _) =>
            {
                try { UcPromptEditor?.FlyoutUndoHistory?.Hide(); } catch { }
                await ExecuteTerminalRewindAsync(capturedStepsBack, capturedPrompt, capturedTurnNum);
            };

            listPanel.Children.Add(rowBtn);
        }
    }

    private static Border CreateUndoBadge(string text, Color bg, Color border, Color fg)
    {
        return new Border
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(fg)
            }
        };
    }

    private static string FormatTurnTimestamp(DateTime localTime)
    {
        var diff = DateTime.Now - localTime;
        if (diff.TotalSeconds < 60) return "gerade eben";
        if (diff.TotalMinutes < 60) return $"vor {(int)diff.TotalMinutes} Min.";
        if (localTime.Date == DateTime.Today) return localTime.ToString("HH:mm 'Uhr'");
        return localTime.ToString("dd.MM. HH:mm");
    }

    /// <summary>
    /// Führt das Zurückspulen (/undo) über das native RewindModel von agy.exe im ConPTY-Terminal aus:
    /// 1. Sendet '/undo\r' (öffnet model.RewindModel mit Cursor auf '(current)' am Listenende).
    /// 2. Navigiert 'stepsBack' Einträge per KeyUp (\x1b[A) nach oben zum Ziel-Turn und bestätigt per Enter (\r).
    /// 3. Leert das durch RewindSelectedMsg beschriebene CLI-TUI-Eingabefeld per Doppel-Escape (&lt; 300 ms)
    ///    und stellt den Prompt komfortabel im Dashboard-Eingabefeld (TxtChatInput) wieder her.
    /// </summary>
    private async Task ExecuteTerminalRewindAsync(int stepsBack, string? promptToRestore, int turnNumber)
    {
        if (_isExecutingRewind) return;
        var term = ActiveTerminal?.ConPTYTerm;
        if (term == null) return;

        _isExecutingRewind = true;
        try
        {
            int effectiveStepsBack = Math.Max(1, stepsBack);
            TelemetryLogger.Log($"[ExecuteTerminalRewindAsync] Rewinding {effectiveStepsBack} turn(s) back to Turn #{turnNumber}.");

            if (!string.IsNullOrWhiteSpace(promptToRestore) && TxtChatInput != null)
            {
                TxtChatInput.Text = promptToRestore;
                TxtChatInput.SelectionStart = TxtChatInput.Text.Length;
            }

            // 1. /undo im CLI-Terminal öffnen (RewindModel.populate lädt steps aus SQLite)
            term.WriteToTerm("/undo\r");
            await Task.Delay(120);

            // 2. Vom virtuellen Startpunkt '(current)' exakt effectiveStepsBack mal nach oben (\x1b[A) navigieren
            for (int i = 0; i < effectiveStepsBack; i++)
            {
                term.WriteToTerm("\x1b[A");
                await Task.Delay(20);
            }

            await Task.Delay(35);
            term.WriteToTerm("\r");

            // 3. Wenn wir den Prompt ins Dashboard-Eingabefeld übernommen haben, leeren wir das
            //    interne TUI-Textarea von agy.exe über den nativen Doppel-Escape-Shortcut (< 300 ms),
            //    damit beim nächsten Senden aus dem Dashboard keine Text-Dopplung im TUI entsteht.
            if (!string.IsNullOrWhiteSpace(promptToRestore))
            {
                await Task.Delay(120);
                term.WriteToTerm("\x1b");
                await Task.Delay(40);
                term.WriteToTerm("\x1b");

                TxtChatInput?.Focus(FocusState.Programmatic);
            }
            else
            {
                FocusTerminalAndSetUserPause();
            }

            ShowNotice(
                "Turn zurückgesetzt (/undo)",
                !string.IsNullOrWhiteSpace(promptToRestore)
                    ? $"Konversation auf den Stand vor Turn #{turnNumber} zurückgesetzt. Der Prompt wurde ins Eingabefeld geladen."
                    : "Letzter Turn wurde im Terminal zurückgesetzt.",
                InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ExecuteTerminalRewindAsync] Error: {ex.Message}");
        }
        finally
        {
            _isExecutingRewind = false;
        }
    }

    private void BtnConfigSettings_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnConfigSettings_Click)} triggered.");
        ActiveTerminal?.ConPTYTerm?.WriteToTerm("/config\r");
        FocusTerminalAndSetUserPause();
    }
}

// Musebase for Windows (구 LyricsX) — 엔트리포인트 (오버레이 + 트레이 제어)

using System.IO;
using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using Musebase.Windows.Overlay;
using Musebase.Windows.Services;
using Musebase.Browser;
using Musebase.Engine;
using Velopack;

namespace Musebase.Windows;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Velopack: 설치/업데이트/제거 훅 처리. 반드시 다른 앱 로직보다 먼저 실행해야 한다.
        VelopackApp.Build().Run();

        // 개명(LyricsX→Musebase) 데이터 이전 — 설정/캐시/로그를 읽기 전에 수행해야 한다.
        MigrateLegacyAppData();

        // 작업표시줄 우클릭(점프 목록)은 **새 프로세스**를 인자와 함께 띄운다. 이미 돌고 있으면
        // 그 명령만 넘기고 이 프로세스는 끝낸다 — 그러지 않으면 앱이 두 개가 된다.
        var command = TaskbarCommands.ParseCommand(args);
        if (!TaskbarCommands.ClaimInstance(command)) return;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            var settings = AppSettings.Load();
            Loc.Initialize(settings.UiLanguage); // UI 다국어: 창 생성 전에 언어 확정
            var nowPlaying = await NowPlayingService.CreateAsync();

            // ---- 텔레메트리(익명 옵트인, ADR-0004) ----
            // 동의가 꺼져 있으면 Track이 즉시 무시(수집 자체 안 함). 큐·업로드는 클라이언트가 관리.
            var telemetry = new TelemetryClient(settings, Log.Write, appSessionProps: () =>
                new Dictionary<string, object?>
                {
                    ["uiLang"] = Loc.CurrentCode,
                    ["targetLang"] = settings.EffectiveTargetLanguage,
                    ["engine"] = settings.EffectiveTranslationEngine,
                    ["sources"] = settings.EnabledLyricsSources.ToArray(),
                    ["sourceMode"] = settings.PlaybackSource,
                    ["osVersion"] = Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10",
                });
            telemetry.StartUploader();

            // 비처리 예외 → error 이벤트(kind/frame/fatal만 — 메시지 본문·경로 금지)
            app.DispatcherUnhandledException += (_, e) =>
            {
                telemetry.TrackError(e.Exception, fatal: true);
                telemetry.FlushPendingToDisk(); // 프로세스 종료 전 큐 보존(다음 실행에서 업로드)
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex) telemetry.TrackError(ex, e.IsTerminating);
                telemetry.FlushPendingToDisk();
            };

            // 재생 소스 앱 통계는 코디네이터(엔진 계측)가 발화하고, 클라이언트가 appId별 하루 1회로 디바운스한다.

            // 번역: SQLite 라인 캐시 + 레지스트리에서 선택된 엔진(키 없으면 무키 무료로 폴백)
            var cacheDb = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Musebase", "translations.db");
            var translationCache = new Musebase.Core.Translation.SqliteTranslationCache(cacheDb);

            // 설정 → 플랫폼 무관 엔진 구성(소스/엔진/키/캐시). 저장 시 최신값으로 다시 읽는다.
            EngineConfig CurrentConfig() => new(
                settings.EnabledLyricsSources,
                settings.EffectiveTranslationEngine,
                new Musebase.Core.Translation.TranslatorOptions(
                    DeeplApiKey: settings.DeeplApiKey,
                    LibreEndpoint: settings.LibreTranslateEndpoint,
                    LibreApiKey: settings.LibreTranslateApiKey,
                    GoogleApiKey: settings.GoogleApiKey,
                    OpenRouterApiKey: settings.OpenRouterApiKey,
                    OpenRouterModel: settings.OpenRouterModel),
                settings.EffectiveTargetLanguage,
                settings.ShowOnlyTargetTranslation,
                settings.ManualOffsetSeconds,
                cacheDb,
                // 폴백 켬 + 주 엔진이 무키 무료 기본이 아닐 때만 무료 엔진(MyMemory)으로 자동 전환.
                TranslationFallbackEngineId:
                    settings.TranslationFallbackToFree
                    && !string.Equals(settings.EffectiveTranslationEngine, Musebase.Core.Translation.TranslatorRegistry.DefaultFreeEngine, StringComparison.OrdinalIgnoreCase)
                        ? Musebase.Core.Translation.TranslatorRegistry.DefaultFreeEngine : null,
                // 트레이 토글: 끄면 API 호출 없이 캐시된 번역만 표시(유료 사용량 차단).
                ApiTranslationEnabled: settings.ApiTranslationEnabled,
                // 개인 가사 서버(선택) — 비면 사용하지 않는다.
                LyricsServerEndpoint: settings.LyricsServerEndpoint,
                LyricsServerToken: settings.LyricsServerToken);

            Log.Write($"[sources] 활성 가사 소스: {string.Join(", ", settings.EnabledLyricsSources)}");
            Log.Write($"[translate] 엔진={settings.EffectiveTranslationEngine}");

            // 트레이/미니창은 아래에서 생성되지만, 번역 실패 콜백·표시 동기화가 이들을 참조하므로 선언만 먼저.
            H.NotifyIcon.TaskbarIcon? tray = null;
            MiniWindow? miniWindow = null;

            // 오버레이 좌상단 버튼이 부른다 — 떠 있으면 감추고, 없으면 앞으로 가져온다.
            void TogglePanel()
            {
                if (miniWindow is not { } mini) return;
                if (mini is { IsVisible: true, WindowState: not WindowState.Minimized }) mini.Hide();
                else mini.ShowFromTray();
            }

            // 브라우저 디스플레이 서버(인프로세스 Kestrel). null=꺼짐. 토글/자동시작/종료 경로가 공유.
            BrowserDisplayServer? browserServer = null;

            // 번역 실패 사용자 힌트: 같은 kind는 세션 1회만(곡마다 스팸 금지). 로그는 매 실패 기록.
            var reportedFailureKinds = new HashSet<Musebase.Core.Translation.TranslatorFailureKind>();
            static string LocalizeFailureHint(Musebase.Core.Translation.TranslatorFailureKind kind) => kind switch
            {
                Musebase.Core.Translation.TranslatorFailureKind.Quota => Loc.T("translate.fail.quota"),
                Musebase.Core.Translation.TranslatorFailureKind.Auth => Loc.T("translate.fail.auth"),
                Musebase.Core.Translation.TranslatorFailureKind.RateLimit => Loc.T("translate.fail.rate"),
                Musebase.Core.Translation.TranslatorFailureKind.Server => Loc.T("translate.fail.server"),
                Musebase.Core.Translation.TranslatorFailureKind.Network => Loc.T("translate.fail.network"),
                _ => Loc.T("translate.fail.other"),
            };
            void OnTranslationFailure(Musebase.Core.Translation.TranslatorFailure f)
            {
                Log.Write($"[translate] 실패: engine={f.EngineId} status={(f.HttpStatus?.ToString() ?? "-")} kind={f.Kind}");
                if (!reportedFailureKinds.Add(f.Kind)) return; // 세션당 kind 1회만 사용자 힌트
                var hint = LocalizeFailureHint(f.Kind);
                app.Dispatcher.BeginInvoke(() =>
                {
                    if (tray is { } t) t.ToolTipText = Loc.T("tray.tooltip.status", ("status", hint));
                    miniWindow?.SetStatus(hint);
                });
            }

            // 공유 조합 팩토리로 코디네이터 조립(동일 조합을 Android/서버가 재사용)
            var coordinator = LyricsEngineFactory.Create(
                nowPlaying, new WpfEngineDispatcher(app.Dispatcher), CurrentConfig(), translationCache, Log.Write,
                telemetry: telemetry, // 엔진 계측(lyrics_search/translation/wrong_lyrics/…) 활성화
                onTranslationFailure: OnTranslationFailure); // 번역 실패 로깅·힌트

            // "틀린 가사" 억제 목록을 설정에서 복원하고 변경 시 영속화
            foreach (var key in settings.SuppressedTracks) coordinator.SuppressedTrackKeys.Add(key);
            coordinator.SuppressedTracksChanged += () =>
            {
                settings.SuppressedTracks = coordinator.SuppressedTrackKeys.ToList();
                settings.Save();
            };

            // "연주곡" 목록도 같은 방식으로 — 서버 표시의 로컬 사본(오프라인·서버 없는 경우).
            foreach (var key in settings.InstrumentalTracks) coordinator.InstrumentalTrackKeys.Add(key);
            coordinator.InstrumentalTracksChanged += () =>
            {
                settings.InstrumentalTracks = coordinator.InstrumentalTrackKeys.ToList();
                settings.Save();
            };

            var overlay = new OverlayWindow(settings);
            overlay.SetUserVisible(settings.OverlayVisible);

            // 전체화면 앱(게임/영상) 활성 시 오버레이 자동 숨김.
            // **오버레이가 있는 모니터만** 본다 — 듀얼 모니터에서 옆 화면의 전체화면 때문에
            // 가사창이 사라지면(가리지도 않는데) 고장으로 보인다. 사람이 오버레이를 다른
            // 모니터로 옮길 수 있으므로 핸들을 캐시하지 않고 그때그때 읽는다.
            var fullscreenDetector = new FullscreenDetector(
                app.Dispatcher,
                () => new System.Windows.Interop.WindowInteropHelper(overlay).Handle);
            fullscreenDetector.FullscreenChanged += full =>
            {
                overlay.SetFullscreenSuppressed(full);
                Log.Write($"[fullscreen] {(full ? "같은 모니터에서 감지 → 오버레이 숨김" : "해제 → 오버레이 복원")}");
            };

            // 재생 소스 선택 적용 (자동/특정 플레이어, 브라우저 제외 기본)
            nowPlaying.SetSource(settings.PlaybackSource, settings.IncludeBrowsers, settings.PreferredSources);
            // 설정 창의 "선호 음악 앱" 목록은 지금 열려 있는 SMTC 세션에서 만든다.
            SettingsWindow.AvailableSourcesProvider = nowPlaying.GetAvailableSources;

            // 일시정지 중 오버레이 자동 숨김 (--demo에서는 재생 상태가 없으므로 제외)
            if (!args.Contains("--demo"))
            {
                overlay.SetPausedSuppressed(!nowPlaying.IsPlaying);
                nowPlaying.IsPlayingChanged += playing =>
                    app.Dispatcher.BeginInvoke(() => overlay.SetPausedSuppressed(!playing));

                // 재생 상태 변경 시 미니창 재생 버튼(재생/일시정지·활성) 갱신.
                nowPlaying.IsPlayingChanged += _ =>
                    app.Dispatcher.BeginInvoke(() => miniWindow?.RefreshPlayback());
            }

            // 오버레이 좌하단의 제어판 여닫기 버튼. 마우스 오버 시에만 표시.
            // 재생 상태와 무관하므로 --demo에서도 건다 — 그 플래그는 화면을 눈으로 검증하라고
            // 있는 것인데, 빼 두면 정작 버튼 배치를 확인할 수 없다.
            overlay.EnablePanelButton(
                visibleProvider: () => miniWindow is { IsVisible: true, WindowState: not WindowState.Minimized },
                onToggle: TogglePanel);

            // ---- 트레이 메뉴 ----
            var trackItem = new MenuItem { Header = Loc.T("status.noTrack"), IsEnabled = false };
            var overlayToggle = new MenuItem { Header = Loc.T("tray.overlay.show"), IsCheckable = true, IsChecked = settings.OverlayVisible };
            var moveToggle = new MenuItem { Header = Loc.T("tray.overlay.moveMode"), IsCheckable = true };
            var sourceMenu = new MenuItem { Header = Loc.T("tray.source") };
            var browserDisplayToggle = new MenuItem { Header = Loc.T("tray.browserDisplay"), IsCheckable = true, IsChecked = settings.BrowserDisplayEnabled };
            // 유료 API(DeepL/Google) 사용량 차단 스위치 — 끄면 새 번역 요청 없이 캐시된 번역만 표시.
            var apiTranslationToggle = new MenuItem
            {
                Header = Loc.T("tray.apiTranslation"),
                IsCheckable = true,
                IsChecked = settings.ApiTranslationEnabled,
                ToolTip = Loc.T("tray.apiTranslation.tooltip"),
            };

            void ApplySource(string mode, bool includeBrowsers)
            {
                settings.PlaybackSource = mode;
                settings.IncludeBrowsers = includeBrowsers;
                settings.Save();
                nowPlaying.SetSource(mode, includeBrowsers, settings.PreferredSources);
                Log.Write($"[source] 소스={mode}, 브라우저포함={includeBrowsers}, " +
                          $"선호앱={(settings.PreferredSources.Count == 0 ? "(자동)" : string.Join(",", settings.PreferredSources))}");
            }

            // 트레이 열릴 때마다 현재 감지된 SMTC 세션으로 소스 하위 메뉴를 재구성한다.
            void RebuildSourceMenu()
            {
                sourceMenu.Items.Clear();
                var mode = nowPlaying.SourceMode;

                var autoItem = new MenuItem
                {
                    Header = Loc.T("tray.source.auto"),
                    IsCheckable = true,
                    IsChecked = string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase),
                };
                autoItem.Click += (_, _) => ApplySource("auto", settings.IncludeBrowsers);
                sourceMenu.Items.Add(autoItem);

                var browsersItem = new MenuItem
                {
                    Header = Loc.T("tray.source.includeBrowsers"),
                    IsCheckable = true,
                    IsChecked = settings.IncludeBrowsers,
                };
                browsersItem.Click += (_, _) => ApplySource(nowPlaying.SourceMode, browsersItem.IsChecked);
                sourceMenu.Items.Add(browsersItem);

                sourceMenu.Items.Add(new Separator());

                var sources = nowPlaying.GetAvailableSources();
                if (sources.Count == 0)
                {
                    sourceMenu.Items.Add(new MenuItem { Header = Loc.T("tray.source.none"), IsEnabled = false });
                }
                else
                {
                    foreach (var id in sources)
                    {
                        var captured = id;
                        var item = new MenuItem
                        {
                            Header = NowPlayingService.IsBrowser(id) ? $"{id}  🌐" : id,
                            IsCheckable = true,
                            IsChecked = string.Equals(mode, id, StringComparison.OrdinalIgnoreCase),
                        };
                        item.Click += (_, _) => ApplySource(captured, settings.IncludeBrowsers);
                        sourceMenu.Items.Add(item);
                    }
                }

                // 설정에서 고른 선호 앱(또는 고정해 둔 앱) 중 지금 SMTC에 없는 것도 흐리게 보여 준다 —
                // 설정 목록엔 있는데 트레이엔 없어서 "왜 안 뜨지"로 헤매는 일을 없앤다.
                var missing = settings.PreferredSources
                    .Concat(string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase) ? [] : new[] { mode })
                    .Where(id => !string.IsNullOrWhiteSpace(id)
                                 && !sources.Contains(id, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var id in missing)
                {
                    var captured = id;
                    var item = new MenuItem
                    {
                        Header = MenuText(Loc.T("tray.source.notRunning", ("source", id))),
                        IsCheckable = true,
                        IsChecked = string.Equals(mode, id, StringComparison.OrdinalIgnoreCase),
                        Opacity = 0.55, // 지금은 못 잡는다는 신호 — 고르는 것 자체는 막지 않는다
                    };
                    item.Click += (_, _) => ApplySource(captured, settings.IncludeBrowsers);
                    sourceMenu.Items.Add(item);
                }
            }
            var offsetLabel = new MenuItem { IsEnabled = false };
            var offsetPlus = new MenuItem { Header = Loc.T("tray.offset.faster") };
            var offsetMinus = new MenuItem { Header = Loc.T("tray.offset.slower") };
            var offsetReset = new MenuItem { Header = Loc.T("tray.offset.reset") };
            var startupToggle = new MenuItem
            {
                Header = Loc.T("tray.startup"),
                IsCheckable = true,
                IsChecked = StartupManager.IsEnabled(),
            };
            startupToggle.Click += (_, _) =>
            {
                try
                {
                    StartupManager.SetEnabled(startupToggle.IsChecked);
                }
                catch (Exception e)
                {
                    Log.Write($"[startup] 설정 실패: {e.Message}");
                    startupToggle.IsChecked = StartupManager.IsEnabled();
                }
            };
            // ---- 트레이·미니창 공유 동작(중복 구현 방지: 같은 로컬 함수를 호출) ----
            LyricsEditorWindow? editorWindow = null;
            MeaningWindow? meaningWindow = null;
            void MediaPrevious() { telemetry.CountFeature("mediaControls"); _ = nowPlaying.SkipPreviousAsync(); }
            void MediaPlayPause() { telemetry.CountFeature("mediaControls"); _ = nowPlaying.TogglePlayPauseAsync(); }
            void MediaNext() { telemetry.CountFeature("mediaControls"); _ = nowPlaying.SkipNextAsync(); }
            bool HasLyrics() => coordinator.CurrentLyrics is not null && coordinator.CurrentTrack is not null;
            void OpenSearch()
            {
                telemetry.CountFeature("search");
                new SearchWindow(coordinator).Show();
            }
            void OpenLyricsEditor()
            {
                if (coordinator.CurrentLyrics is not { } lyrics || coordinator.CurrentTrack is not { } track) return;
                telemetry.CountFeature("edit");
                if (editorWindow is { IsLoaded: true })
                {
                    editorWindow.Activate();
                    return;
                }
                editorWindow = new LyricsEditorWindow(
                    track.ToString(), lyrics,
                    edited => coordinator.SaveEditedLyrics(track, edited));
                editorWindow.Show();
            }
            void MarkWrong() => coordinator.MarkWrongLyrics();
            // 연주곡 표시 토글 — 표시하면 가사를 지우고 이 기기·서버 모두 다시 찾지 않는다.
            void ToggleInstrumental()
            {
                if (coordinator.CurrentTrack is null) return;
                coordinator.SetCurrentInstrumental(!coordinator.IsCurrentInstrumental);
                miniWindow?.RefreshLyricsFeatures();
            }
            void OpenMeaning()
            {
                if (coordinator.CurrentTrack is null) return;
                telemetry.CountFeature("meaning");
                if (meaningWindow is { IsLoaded: true })
                {
                    meaningWindow.Activate();
                    return;
                }
                meaningWindow = new MeaningWindow(coordinator);
                meaningWindow.Show();
            }

            var searchItem = new MenuItem { Header = Loc.T("tray.search") };
            searchItem.Click += (_, _) => OpenSearch();

            // ---- 현재 가사 편집 / 내보내기 ----
            var editItem = new MenuItem { Header = Loc.T("tray.edit") };
            var exportItem = new MenuItem { Header = Loc.T("tray.export") };
            editItem.Click += (_, _) => OpenLyricsEditor();

            exportItem.Click += (_, _) =>
            {
                if (coordinator.CurrentLyrics is not { } lyrics || coordinator.CurrentTrack is not { } track) return;
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = Loc.T("export.filter"),
                    DefaultExt = ".lrc",
                    FileName = SanitizeFileName($"{track.Artist} - {track.Title}") + ".lrc",
                };
                if (dialog.ShowDialog() != true) return;
                telemetry.CountFeature("export");
                try
                {
                    // 이중언어: [mm:ss.xx]원문【번역】 (표준 플레이어 호환).
                    // 화면과 동일하게 대상 언어(기계번역 tr:{target}) 번역을 우선 포함.
                    var lrc = lyrics.ToLegacyString(coordinator.TargetLanguage?.ToLowerInvariant());
                    File.WriteAllText(dialog.FileName, lrc, new System.Text.UTF8Encoding(false));
                    Log.Write($"[export] {dialog.FileName}");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Loc.T("export.fail", ("error", ex.Message)), "Musebase", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };

            // 곡의 의미 — 서버가 미리 만들어 둔 문단을 읽기만 한다(생성은 서버 관리자 화면에서).
            var meaningItem = new MenuItem { Header = Loc.T("tray.meaning") };
            meaningItem.Click += (_, _) => OpenMeaning();

            // 현재 가사가 틀렸을 때: 표시 중단 + 캐시 제거 + 재검색 억제
            var wrongItem = new MenuItem { Header = Loc.T("tray.wrong") };
            wrongItem.Click += (_, _) => MarkWrong();

            // 연주곡인데 가사가 붙었을 때(또는 가사 없는 연주곡을 기억해 둘 때)
            var instrumentalItem = new MenuItem { Header = Loc.T("tray.instrumental") };
            instrumentalItem.Click += (_, _) => ToggleInstrumental();

            var openMiniItem = new MenuItem { Header = Loc.T("mini.open") };
            openMiniItem.Click += (_, _) => miniWindow?.ShowFromTray();

            var settingsItem = new MenuItem { Header = Loc.T("tray.settings") };
            var exitItem = new MenuItem { Header = Loc.T("tray.exit") };

            // ---- 자동 업데이트 (Velopack + GitHub Releases) ----
            var updater = new UpdateService();
            Velopack.UpdateInfo? pendingUpdate = null;
            var updateItem = new MenuItem { Header = Loc.T("tray.update.check", ("version", updater.CurrentVersion.ToString())) };

            void UpdateUpdateItemText() =>
                updateItem.Header = pendingUpdate is { } p
                    ? Loc.T("tray.update.install", ("version", p.TargetFullRelease.Version.ToString()))
                    : Loc.T("tray.update.check", ("version", updater.CurrentVersion.ToString()));

            async Task RunUpdateCheckAsync(bool userInitiated)
            {
                try
                {
                    if (!updater.IsInstalled)
                    {
                        if (userInitiated)
                            MessageBox.Show(
                                Loc.T("update.dev", ("version", updater.CurrentVersion.ToString())),
                                Loc.T("update.title"), MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    var info = pendingUpdate ?? await updater.CheckAsync();
                    if (info is null)
                    {
                        if (userInitiated)
                            MessageBox.Show(
                                Loc.T("update.latest", ("version", updater.CurrentVersion.ToString())),
                                Loc.T("update.title"), MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    var newVersion = info.TargetFullRelease.Version.ToString();
                    pendingUpdate = info;
                    UpdateUpdateItemText();

                    if (!userInitiated)
                    {
                        Log.Write($"[update] 새 버전 사용 가능: v{newVersion}");
                        return; // 자동 확인은 메뉴 라벨만 갱신(비침습)
                    }

                    var answer = MessageBox.Show(
                        Loc.T("update.available", ("version", newVersion), ("current", updater.CurrentVersion.ToString())),
                        Loc.T("update.title"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer == MessageBoxResult.Yes)
                    {
                        settings.Save();
                        Log.Write($"[update] v{newVersion} 설치 후 재시작");
                        await updater.DownloadAndApplyAsync(info); // 프로세스 재시작
                    }
                }
                catch (Exception e)
                {
                    Log.Write($"[update] 확인 실패: {e.Message}");
                    if (userInitiated)
                        MessageBox.Show(
                            Loc.T("update.error", ("error", e.Message)),
                            Loc.T("update.title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }

            updateItem.Click += async (_, _) => await RunUpdateCheckAsync(userInitiated: true);

            // 번역 구성(엔진·키·대상 언어·API 사용 여부)을 현재 설정으로 다시 적용한다.
            // 설정 저장과 트레이의 "API 번역 사용" 토글이 같은 경로를 공유한다.
            void ApplyTranslationConfig(string reason)
            {
                var cfg = CurrentConfig();
                reportedFailureKinds.Clear(); // 엔진/폴백 변경 시 힌트를 다시 안내할 수 있게 초기화
                coordinator.Translation = LyricsEngineFactory.BuildTranslation(cfg, translationCache, OnTranslationFailure);
                coordinator.TargetLanguage = cfg.TargetLanguage;
                coordinator.ShowOnlyTargetTranslation = cfg.ShowOnlyTargetTranslation;
                coordinator.RefreshCurrentLine(); // 표시 정책 변경 즉시 반영
                Log.Write($"[{reason}] engine={cfg.TranslationEngineId}, lang={cfg.TargetLanguage}, " +
                          $"fallback={cfg.TranslationFallbackEngineId ?? "-"}, api={(cfg.ApiTranslationEnabled ? "on" : "off")}");
            }

            SettingsWindow? settingsWindow = null;
            void OpenSettings()
            {
                if (settingsWindow is { IsLoaded: true })
                {
                    settingsWindow.Activate();
                    return;
                }
                settingsWindow = new SettingsWindow(settings, onSaved: () =>
                {
                    ApplyTranslationConfig("settings");
                    overlay.ApplyStyle();
                    // 선호 음악 앱이 바뀌었을 수 있으므로 소스 선택도 다시 적용한다.
                    ApplySource(settings.PlaybackSource, settings.IncludeBrowsers);
                    // 가사 서버 주소·토큰 변경도 재시작 없이 반영한다.
                    LyricsEngineFactory.ApplyServer(coordinator, CurrentConfig(), Log.Write);
                },
                onCheckUpdates: () => _ = RunUpdateCheckAsync(userInitiated: true));
                settingsWindow.Show();
            }
            settingsItem.Click += (_, _) => OpenSettings();

            void UpdateOffsetLabel() =>
                offsetLabel.Header = Loc.T("tray.offset.label", ("value", coordinator.ManualOffsetSeconds.ToString("+0.0;-0.0;0")));
            UpdateOffsetLabel();

            // 오버레이 표시 상태를 트레이·미니창과 동기화하며 설정에 저장.
            void SetOverlayVisible(bool visible)
            {
                settings.OverlayVisible = visible;
                overlay.SetUserVisible(visible);
                settings.Save();
                overlayToggle.IsChecked = visible;
                miniWindow?.SyncOverlayVisible(visible);
            }
            // 미니창(작업표시줄)에서 오버레이 되살리기 — 사용자 숨김/일시정지/가림방지 억제를 해제.
            void ReviveOverlay()
            {
                overlay.ReviveVisible();
                // 되살리기는 "사용자 숨김"만 푼다 — 일시정지 중이면 여전히 숨어 있어야 하므로
                // 지금 재생 상태를 다시 알려 준다(그 판단은 오버레이가 한다).
                if (!args.Contains("--demo")) overlay.SetPausedSuppressed(!nowPlaying.IsPlaying);
                settings.OverlayVisible = true;
                settings.Save();
                overlayToggle.IsChecked = true;
                miniWindow?.SyncOverlayVisible(true);
            }
            // 종료(트레이/미니창 공통): 미니창 실제 닫힘 허용 후 앱 종료.
            void ExitApp()
            {
                miniWindow?.CloseForExit();
                app.Shutdown(); // 브라우저 서버 정리는 app.Exit 핸들러에서(설정은 유지 → 다음 실행 자동 시작)
            }

            // ---- 브라우저 디스플레이(태블릿/TV) 수명주기 ----
            // 실제 접속용 URL(LAN이면 사설 IPv4, 아니면 localhost) + 실제 바인딩 포트(포트=0 대응).
            string BrowserDisplayUrl(BrowserDisplayServer server)
            {
                var port = settings.BrowserDisplayPort;
                var bound = server.Urls
                    .Select(u => Uri.TryCreate(
                        u.Replace("0.0.0.0", "localhost").Replace("[::]", "localhost").Replace("+", "localhost"),
                        UriKind.Absolute, out var uri) ? uri : null)
                    .FirstOrDefault(u => u is not null);
                if (bound is not null) port = bound.Port;
                var host = settings.BrowserDisplayLan && LocalLanIPv4() is { } ip ? ip : "localhost";
                return $"http://{host}:{port}";
            }

            async Task StartBrowserDisplayAsync(bool userInitiated)
            {
                if (browserServer is not null) return; // 이미 실행 중
                try
                {
                    browserServer = await BrowserDisplayServer.StartAsync(new BrowserDisplayOptions(
                        Port: settings.BrowserDisplayPort,
                        ListenLan: settings.BrowserDisplayLan,
                        Log: Log.Write));
                    coordinator.StateChanged += browserServer.Publish; // 표시 상태 방송 연결
                    browserServer.Publish(coordinator.CurrentState);    // 접속 전이라도 현재 상태 1회 반영
                    telemetry.CountFeature("browserDisplay");

                    var url = BrowserDisplayUrl(browserServer);
                    settings.BrowserDisplayEnabled = true;
                    settings.Save();
                    browserDisplayToggle.IsChecked = true;
                    Log.Write($"[browser] 시작: 리슨={string.Join(", ", browserServer.Urls)} 안내URL={url}");

                    // URL 노출: 트레이 툴팁·미니창 상태 + (사용자 조작 시) 안내 다이얼로그.
                    var statusText = Loc.T("browserDisplay.status.on", ("url", url));
                    if (tray is { } t) t.ToolTipText = Loc.T("tray.tooltip.status", ("status", statusText));
                    miniWindow?.SetStatus(statusText);
                    if (userInitiated)
                        MessageBox.Show(
                            Loc.T("browserDisplay.dialog.body", ("url", url)),
                            Loc.T("browserDisplay.dialog.title"),
                            MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception e)
                {
                    Log.Write($"[browser] 시작 실패: {e.Message}");
                    if (browserServer is { } failed)
                    {
                        coordinator.StateChanged -= failed.Publish;
                        try { await failed.DisposeAsync(); } catch { /* 정리 실패 무시 */ }
                        browserServer = null;
                    }
                    settings.BrowserDisplayEnabled = false;
                    settings.Save();
                    browserDisplayToggle.IsChecked = false;
                    MessageBox.Show(
                        Loc.T("browserDisplay.fail", ("port", settings.BrowserDisplayPort.ToString()), ("error", e.Message)),
                        Loc.T("browserDisplay.dialog.title"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }

            async Task StopBrowserDisplayAsync(bool save)
            {
                if (browserServer is not { } server) return;
                coordinator.StateChanged -= server.Publish;
                browserServer = null;
                try { await server.DisposeAsync(); }
                catch (Exception e) { Log.Write($"[browser] 정지 실패: {e.Message}"); }
                if (save)
                {
                    settings.BrowserDisplayEnabled = false;
                    settings.Save();
                }
                browserDisplayToggle.IsChecked = false;
                Log.Write("[browser] 정지");
            }

            browserDisplayToggle.Click += async (_, _) =>
            {
                if (browserDisplayToggle.IsChecked) await StartBrowserDisplayAsync(userInitiated: true);
                else await StopBrowserDisplayAsync(save: true);
            };

            // API 번역 사용/미사용 — 끄면 새 번역 요청을 보내지 않고(유료 사용량 0) 캐시된 번역만 남는다.
            // 다시 켜면 지금 재생 중인 곡부터 바로 번역한다(다음 곡을 기다리지 않는다).
            apiTranslationToggle.Click += (_, _) =>
            {
                settings.ApiTranslationEnabled = apiTranslationToggle.IsChecked;
                settings.Save();
                ApplyTranslationConfig("translate.api");
                _ = coordinator.RetranslateCurrentAsync();
            };

            overlayToggle.Click += (_, _) => SetOverlayVisible(overlayToggle.IsChecked);
            moveToggle.Click += (_, _) => overlay.SetMoveMode(moveToggle.IsChecked);
            overlay.MoveModeChanged += moveMode => moveToggle.IsChecked = moveMode; // 자물쇠 버튼과 동기화
            offsetPlus.Click += (_, _) => AdjustOffset(0.5);
            offsetMinus.Click += (_, _) => AdjustOffset(-0.5);
            offsetReset.Click += (_, _) => AdjustOffset(null);
            exitItem.Click += (_, _) => ExitApp();

            void AdjustOffset(double? delta)
            {
                telemetry.CountFeature("offset");
                coordinator.ManualOffsetSeconds = delta is { } d ? coordinator.ManualOffsetSeconds + d : 0;
                settings.ManualOffsetSeconds = coordinator.ManualOffsetSeconds;
                settings.Save();
                UpdateOffsetLabel();
                miniWindow?.RefreshOffset();
            }

            var menu = new ContextMenu();
            // 편집/내보내기는 재생 곡+가사가 있을 때만 활성
            menu.Opened += (_, _) =>
            {
                var hasLyrics = coordinator.CurrentLyrics is not null && coordinator.CurrentTrack is not null;
                editItem.IsEnabled = hasLyrics;
                exportItem.IsEnabled = hasLyrics;
                wrongItem.IsEnabled = hasLyrics;
                instrumentalItem.IsEnabled = coordinator.CurrentTrack is not null;
                instrumentalItem.Header = Loc.T(coordinator.IsCurrentInstrumental ? "tray.instrumental.undo" : "tray.instrumental");
                // 의미는 가사가 없어도 볼 수 있다(서버에 곡만 있으면 된다).
                meaningItem.IsEnabled = coordinator.CurrentTrack is not null;
                RebuildSourceMenu();
            };
            menu.Items.Add(trackItem);
            menu.Items.Add(searchItem);
            menu.Items.Add(editItem);
            menu.Items.Add(exportItem);
            menu.Items.Add(meaningItem);
            menu.Items.Add(wrongItem);
            menu.Items.Add(instrumentalItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(overlayToggle);
            menu.Items.Add(moveToggle);
            menu.Items.Add(sourceMenu);
            menu.Items.Add(browserDisplayToggle);
            menu.Items.Add(apiTranslationToggle);
            menu.Items.Add(new Separator());
            menu.Items.Add(offsetLabel);
            menu.Items.Add(offsetPlus);
            menu.Items.Add(offsetMinus);
            menu.Items.Add(offsetReset);
            menu.Items.Add(new Separator());
            menu.Items.Add(startupToggle);
            menu.Items.Add(updateItem);
            menu.Items.Add(openMiniItem);
            menu.Items.Add(settingsItem);
            menu.Items.Add(exitItem);

            var appIcon = CreateTrayIcon(); // 트레이·미니창이 공유하는 런타임 아이콘(녹색 원 + M)
            tray = new TaskbarIcon
            {
                Icon = appIcon,
                ToolTipText = Loc.T("tray.tooltip.version", ("version", updater.CurrentVersion.ToString())),
                ContextMenu = menu,
            };
            // H.NotifyIcon 2.x는 명시적 생성이 필요할 수 있다 (없으면 아이콘 미표시)
            try
            {
                tray.ForceCreate(enablesEfficiencyMode: false);
            }
            catch (Exception e)
            {
                Log.Write($"[tray] ForceCreate 실패: {e.Message}");
            }

            // ---- 작업표시줄 상주 미니창(컨트롤 허브) ----
            // 콜백은 위 트레이 로컬 함수를 그대로 주입 → 트레이/미니창이 같은 코드 경로를 공유.
            // 오버레이 우상단 숨기기 — 가사가 지금 거슬리는 그 자리에서 바로 치울 수 있게.
            // 트레이 항목이 다 만들어진 뒤에 건다(SetOverlayVisible이 overlayToggle을 잡는다).
            overlay.EnableCloseButton(() => SetOverlayVisible(false));

            miniWindow = new MiniWindow(appIcon, new MiniWindowActions(
                IsOverlayVisible: () => settings.OverlayVisible,
                SetOverlayVisible: SetOverlayVisible,
                ReviveOverlay: ReviveOverlay,
                OpenSettings: OpenSettings,
                Exit: ExitApp,
                GetControls: () => nowPlaying.GetControls(),
                IsPlaying: () => nowPlaying.IsPlaying,
                OnPrevious: MediaPrevious,
                OnPlayPause: MediaPlayPause,
                OnNext: MediaNext,
                AdjustOffset: AdjustOffset,
                GetOffset: () => coordinator.ManualOffsetSeconds,
                OpenSearch: OpenSearch,
                OpenLyricsEditor: OpenLyricsEditor,
                MarkWrong: MarkWrong,
                HasLyrics: HasLyrics,
                InstrumentalState: () => coordinator.CurrentTrack is null ? null : coordinator.IsCurrentInstrumental,
                ToggleInstrumental: ToggleInstrumental,
                CloseToTray: () => settings.MiniWindowCloseToTray,
                // 가사 서버가 없으면 전부 null이라 커버·좋아요 자리가 조용히 비워진다.
                OpenMeaning: OpenMeaning,
                GetExtras: GetExtras,
                SetLoved: loved => WithTrack(t => coordinator.RemoteCache?.SetLovedAsync(t.Title, t.Artist, loved)),
                RefreshCover: () => WithTrack(t => coordinator.RemoteCache?.RefreshCoverAsync(t.Title, t.Artist)),
                // 재생 앱이 SMTC에 실어 보낸 표지 — 키도 네트워크도 필요 없고 음원과 정확히 맞는다.
                GetThumbnail: () => nowPlaying.GetThumbnailAsync(),
                // 새 곡은 서버가 곧 만든다 — 만드는 중이면 잠시 기다렸다 받는다(곡이 바뀌면 창이 답을 버린다).
                GetMeaning: () => coordinator.CurrentTrack is { } t && coordinator.RemoteCache is { } rc
                    ? Musebase.Core.Search.MeaningFetch.AwaitAsync(rc, t.Title, t.Artist)
                    : Task.FromResult<Musebase.Core.Search.SongMeaningView?>(null),
                MakeMeaning: force => coordinator.CurrentTrack is { } t && coordinator.RemoteCache is { } rc
                    ? rc.RequestMeaningAsync(t.Title, t.Artist, force)
                    : Task.FromResult(Musebase.Core.Search.MeaningRequestResult.Of(
                        Musebase.Core.Search.MeaningRequestStatus.Unavailable)),
                // 이 곡의 서버 화면을 브라우저로 열 때 쓴다(주소가 비면 그 버튼이 사라진다).
                ServerEndpoint: () => settings.LyricsServerEndpoint),
                settings);

            // 재생 중인 곡이 없거나 서버 주소를 안 넣었으면 물어보지 않는다 — 그건 오류가 아니라
            // "쓰지 않는 상태"다. 못 닿은 것(Failed)과 구별해야 화면에 엉뚱한 경고가 뜨지 않는다.
            Task<Musebase.Core.Search.SongExtrasResult> GetExtras() =>
                coordinator.CurrentTrack is { } track && coordinator.RemoteCache is { } cache
                    ? cache.GetExtrasAsync(track.Title, track.Artist)
                    : Task.FromResult(Musebase.Core.Search.SongExtrasResult.NotFound);

            // 재생 중인 곡이 없거나 서버가 없으면 물어보지 않는다.
            Task<Musebase.Core.Search.SongExtras?> WithTrack(
                Func<Musebase.Engine.TrackInfo, Task<Musebase.Core.Search.SongExtras?>?> ask) =>
                coordinator.CurrentTrack is { } track
                    ? ask(track) ?? Task.FromResult<Musebase.Core.Search.SongExtras?>(null)
                    : Task.FromResult<Musebase.Core.Search.SongExtras?>(null);
            miniWindow.SetTrack(coordinator.CurrentTrack?.Title, coordinator.CurrentTrack?.Artist);
            if (coordinator.CurrentStatus is { } cs) miniWindow.SetStatus(LocalizeStatusShort(cs));
            miniWindow.RefreshLyricsFeatures();
            // 앨범 커버 창이므로 시작할 때 바로 보여 준다(예전에는 최소화 상태로 숨어 있었다).
            miniWindow.WindowState = WindowState.Normal;
            miniWindow.Show();

            // 트레이 아이콘 더블클릭 → 미니창 복귀(닫기→트레이 옵션 사용 시 필수 경로).
            tray.TrayLeftMouseDoubleClick += (_, _) => miniWindow?.ShowFromTray();

            // ---- 작업표시줄 우클릭(점프 목록) ----
            // 트레이 메뉴와 **같은 로컬 함수**로 보낸다 — 동작이 갈라지지 않게.
            TaskbarCommands.InstallJumpList();
            TaskbarCommands.Listen(cmd => app.Dispatcher.BeginInvoke(() =>
            {
                switch (cmd)
                {
                    case TaskbarCommands.Panel: miniWindow?.ShowFromTray(); break;
                    case TaskbarCommands.Overlay: SetOverlayVisible(!settings.OverlayVisible); break;
                    case TaskbarCommands.Search: OpenSearch(); break;
                    case TaskbarCommands.Meaning: OpenMeaning(); break;
                    case TaskbarCommands.Settings: OpenSettings(); break;
                    case TaskbarCommands.Exit: ExitApp(); break;
                    default: Log.Write($"[taskbar] 모르는 명령: {cmd}"); break;
                }
            }));

            // 앱이 꺼져 있는 동안 점프 목록으로 들어온 첫 명령도 처리한다(제어판은 어차피 뜬다).
            if (command is { Length: > 0 })
            {
                _ = app.Dispatcher.BeginInvoke(() =>
                {
                    if (command == TaskbarCommands.Exit) ExitApp();
                    else if (command == TaskbarCommands.Settings) OpenSettings();
                    else if (command == TaskbarCommands.Search) OpenSearch();
                });
            }

            app.Exit += (_, _) =>
            {
                // 브라우저 서버 정리: 종료 직전 Kestrel을 멈춰 포트를 해제(설정은 유지 → 다음 실행 자동 시작).
                if (browserServer is { } bs)
                {
                    try { bs.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); }
                    catch { /* 종료 정리 실패 무시 */ }
                    browserServer = null;
                }
                tray.Dispose();
                appIcon.Dispose();
                telemetry.Dispose(); // 세션 feature_use 카운터를 큐로 보존(다음 실행에서 업로드)
                settings.Save();
            };

            // ---- 이벤트 배선 ----
            // 엔진은 구조화된 LyricsStatus를 발행 → 여기서 현지화(UI 분리)
            /// <summary>
    /// 제어판용 짧은 상태. <b>곡명·아티스트를 빼고</b> 소스·품질만 남긴다 —
    /// 그 둘은 바로 위에 이미 제목·아티스트 줄로 나와 있어서, 넣으면 같은 말이 두 번 나오고
    /// (한 줄이라) 정작 뒤쪽 소스 정보가 잘려 나간다.
    ///
    /// 트레이 툴팁·메뉴는 곡명이 있어야 무슨 곡인지 알 수 있으므로 <see cref="LocalizeStatus"/>를
    /// 그대로 쓴다.
    /// </summary>
    static string LocalizeStatusShort(LyricsStatus s) => s.Kind switch
    {
        LyricsStatusKind.NoTrack => Loc.T("status.noTrack"),
        LyricsStatusKind.HiddenByUser => Loc.T("status.short.hidden"),
        LyricsStatusKind.Cache => Loc.T("status.short.cache", ("service", s.Service ?? "")),
        LyricsStatusKind.Searching => Loc.T("status.short.searching"),
        LyricsStatusKind.Found => Loc.T("status.short.found", ("service", s.Service ?? ""), ("quality", (s.Quality ?? 0).ToString("0.00"))),
        LyricsStatusKind.NotFound => Loc.T("status.short.notFound"),
        LyricsStatusKind.Wrong => Loc.T("status.short.wrong"),
        LyricsStatusKind.Manual => Loc.T("status.short.manual", ("service", s.Service ?? "")),
        LyricsStatusKind.Edited => Loc.T("status.short.edited"),
        LyricsStatusKind.Instrumental => Loc.T("status.short.instrumental"),
        _ => "",
    };

    static string LocalizeStatus(LyricsStatus s) => s.Kind switch
            {
                LyricsStatusKind.NoTrack => Loc.T("status.noTrack"),
                LyricsStatusKind.HiddenByUser => Loc.T("status.hidden.user", ("track", s.Track ?? "")),
                LyricsStatusKind.Cache => Loc.T("status.cache", ("track", s.Track ?? ""), ("service", s.Service ?? "")),
                LyricsStatusKind.Searching => Loc.T("status.searching", ("track", s.Track ?? "")),
                LyricsStatusKind.Found => Loc.T("status.found", ("track", s.Track ?? ""), ("service", s.Service ?? ""), ("quality", (s.Quality ?? 0).ToString("0.00"))),
                LyricsStatusKind.NotFound => Loc.T("status.notFound", ("track", s.Track ?? "")),
                LyricsStatusKind.Wrong => Loc.T("status.wrong", ("track", s.Track ?? "")),
                LyricsStatusKind.Manual => Loc.T("status.manual", ("track", s.Track ?? ""), ("service", s.Service ?? "")),
                LyricsStatusKind.Edited => Loc.T("status.edited", ("track", s.Track ?? "")),
                LyricsStatusKind.Instrumental => Loc.T("status.instrumental", ("track", s.Track ?? "")),
                _ => "",
            };

            // 번역 표시 상태(정상/캐시/한도초과 등)를 소스·품질 텍스트 옆에 붙일 접미사.
            static string TranslationSuffix(TranslationDisplayStatus s)
            {
                var key = s switch
                {
                    TranslationDisplayStatus.Translating => "translation.status.translating",
                    TranslationDisplayStatus.Live => "translation.status.live",
                    TranslationDisplayStatus.Cache => "translation.status.cache",
                    TranslationDisplayStatus.Quota => "translation.status.quota",
                    TranslationDisplayStatus.Failed => "translation.status.failed",
                    TranslationDisplayStatus.Disabled => "translation.status.disabled",
                    TranslationDisplayStatus.DisabledCached => "translation.status.disabledCache",
                    _ => null, // None → 표기 안 함
                };
                return key is null ? "" : Loc.T("translation.status.suffix", ("status", Loc.T(key)));
            }

            // 트레이 메뉴가 곡명·상태 때문에 화면 폭만큼 길어지지 않도록 일정 폭에서 줄바꿈한다.
            // (MenuItem.Header에 문자열 대신 줄바꿈되는 TextBlock을 넣는다 — 매번 새 인스턴스여야 한다.)
            static object MenuText(string text) => new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360,
            };

            // 특정 플레이어로 고정해 뒀는데 그 앱이 SMTC에 없으면, "재생 중인 곡 없음" 대신
            // 그 사실을 알려 준다 — 고정해 둔 걸 잊고 "왜 인식이 안 되지"로 헤매기 쉬운 지점이다.
            string? FixedSourceMissing()
            {
                var mode = nowPlaying.SourceMode;
                if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)) return null;
                if (nowPlaying.GetAvailableSources().Contains(mode, StringComparer.OrdinalIgnoreCase)) return null;
                return Loc.T("status.sourceNotRunning", ("source", mode));
            }

            // 가사 상태 + 번역 상태를 합쳐 트레이/미니창에 표시(둘 중 하나만 바뀌어도 재렌더).
            // 광고 구간(필러 MP3 재생 중): 곡이 없어도 직전 곡을 미니창에 계속 보여 준다.
            bool AdPlaying() => nowPlaying.IsAdvertisement && nowPlaying.LastTrack is not null;

            void WidgetStatus(string text) => miniWindow?.SetStatus(AdPlaying() ? Loc.T("mini.adPlaying") : text);

            void RenderStatus()
            {
                var status = coordinator.CurrentStatus;
                if (status is { Kind: LyricsStatusKind.NoTrack } && FixedSourceMissing() is { } notice)
                {
                    trackItem.Header = MenuText(notice);
                    if (tray is { } tt) tt.ToolTipText = Loc.T("tray.tooltip.status", ("status", notice));
                    WidgetStatus(notice);
                    return;
                }

                var suffix = TranslationSuffix(coordinator.CurrentTranslationStatus);
                var text = (status is { } cs ? LocalizeStatus(cs) : "") + suffix;
                trackItem.Header = MenuText(text);
                if (tray is { } t) t.ToolTipText = Loc.T("tray.tooltip.status", ("status", text));
                // 제어판은 곡명·아티스트를 이미 위에 그리므로 짧은 쪽을 준다.
                WidgetStatus((status is { } s2 ? LocalizeStatusShort(s2) : "") + suffix);
            }

            void RefreshWidget()
            {
                RenderStatus();
                if (miniWindow is not { } mw) return;
                var ad = AdPlaying();
                var track = ad ? nowPlaying.LastTrack : coordinator.CurrentTrack;
                mw.SetTrack(track?.Title, track?.Artist);
                mw.RefreshLyricsFeatures();
                mw.RefreshPlayback();
            }

            coordinator.StatusChanged += status =>
            {
                RefreshWidget();
                Log.Write($"[status] {LocalizeStatus(status)}");
            };
            nowPlaying.TrackChanged += _ => app.Dispatcher.BeginInvoke(RefreshWidget);
            nowPlaying.AdvertisementChanged += _ => app.Dispatcher.BeginInvoke(RefreshWidget);

            // 번역 상태만 바뀌어도(예: 검색 후 번역 완료·한도초과) 소스 옆 표기를 갱신.
            coordinator.TranslationStatusChanged += _ => app.Dispatcher.BeginInvoke(RenderStatus);
            // 광고 중 필러 MP3의 곡 정보(Mutefy가 쓰는 상태 파일)가 있으면 가사 줄 자리에 우선 표시한다.
            DisplayLine? coordinatorLine = null;
            FillerNowPlaying.Track? fillerTrack = null;
            void ApplyOverlayLine() =>
                overlay.SetLine(fillerTrack is { } filler ? new DisplayLine(filler.Display, null) : coordinatorLine);
            var fillerTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            fillerTimer.Tick += (_, _) =>
            {
                var current = FillerNowPlaying.TryRead();
                if (current == fillerTrack) return;
                fillerTrack = current;
                ApplyOverlayLine();
            };
            fillerTimer.Start();

            coordinator.CurrentLineChanged += line =>
            {
                coordinatorLine = line;
                ApplyOverlayLine();
                if (line?.Content is { } content)
                    Log.Write($"[line] {content}{(line.Translation is { } t ? $" / {t}" : "")}");
            };
            coordinator.LineProgressChanged += progress =>
            {
                if (fillerTrack is null) overlay.SetProgress(progress);
            };

            // --demo: 내장 데모 가사를 3초 주기로 순환 (오버레이 검증/시연용, SMTC 불필요)
            if (args.Contains("--demo"))
            {
                overlay.SetUserVisible(true);

                // 제어판도 함께 채운다 — 이 플래그는 화면을 눈으로 검증하라고 있는 것인데
                // 지금까지 오버레이만 다뤄, 긴 제목이 어떻게 접히는지 볼 방법이 없었다.
                miniWindow?.SetTrack(
                    "Everything In Its Right Place - 2016 Remaster Extended Version",
                    "Radiohead & The London Contemporary Orchestra");
                miniWindow?.SetStatus(Loc.T("status.short.searching"));

                var demoLines = new (string Content, string Translation)[]
                {
                    ("沈むように溶けてゆくように", "가라앉듯이 녹아내리듯이"),
                    ("二人だけの空が広がる夜に", "둘만의 하늘이 펼쳐지는 밤에"),
                    ("「さよなら」だけだった", "「안녕」뿐이었어"),
                };
                var demoIndex = 0;
                var started = DateTime.Now;
                var demoTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(50),
                };
                demoTimer.Tick += (_, _) =>
                {
                    var elapsed = (DateTime.Now - started).TotalSeconds;
                    var slot = (int)(elapsed / 3.0) % demoLines.Length;
                    if (slot != demoIndex || elapsed < 0.1)
                    {
                        demoIndex = slot;
                        var (c, t) = demoLines[slot];
                        overlay.SetLine(new DisplayLine(c, t, null, 3.0));
                    }
                    overlay.SetProgress(elapsed % 3.0); // 라인 시작 이후 경과(초)
                };
                demoTimer.Start();
                Log.Write("[demo] 데모 모드 시작");
            }

            // 언어 변경 시 트레이 메뉴·툴팁을 즉시 다시 현지화
            void ApplyMenuText()
            {
                overlayToggle.Header = Loc.T("tray.overlay.show");
                moveToggle.Header = Loc.T("tray.overlay.moveMode");
                sourceMenu.Header = Loc.T("tray.source");
                browserDisplayToggle.Header = Loc.T("tray.browserDisplay");
                apiTranslationToggle.Header = Loc.T("tray.apiTranslation");
                apiTranslationToggle.ToolTip = Loc.T("tray.apiTranslation.tooltip");
                offsetPlus.Header = Loc.T("tray.offset.faster");
                offsetMinus.Header = Loc.T("tray.offset.slower");
                offsetReset.Header = Loc.T("tray.offset.reset");
                startupToggle.Header = Loc.T("tray.startup");
                searchItem.Header = Loc.T("tray.search");
                editItem.Header = Loc.T("tray.edit");
                exportItem.Header = Loc.T("tray.export");
                wrongItem.Header = Loc.T("tray.wrong");
                settingsItem.Header = Loc.T("tray.settings");
                exitItem.Header = Loc.T("tray.exit");
                openMiniItem.Header = Loc.T("mini.open");
                UpdateOffsetLabel();
                UpdateUpdateItemText();
                if (coordinator.CurrentTrack is null)
                {
                    trackItem.Header = MenuText(Loc.T("status.noTrack"));
                    if (tray is { } t) t.ToolTipText = Loc.T("tray.tooltip.version", ("version", updater.CurrentVersion.ToString()));
                }
                // 미니창의 곡/상태 텍스트도 새 언어로 다시 현지화(버튼 라벨은 MiniWindow가 자체 처리).
                RefreshWidget();
            }
            Loc.CultureChanged += ApplyMenuText;

            coordinator.Start(); // 배선 완료 후 시작 (캐시/번역/상태 이벤트 유효)
            Log.Write("=== Musebase 시작 ===");

            // 브라우저 디스플레이 자동 시작(설정 켜짐 시). 실패해도 앱 다른 기능엔 영향 없음.
            if (settings.BrowserDisplayEnabled)
                _ = StartBrowserDisplayAsync(userInitiated: false);

            // 텔레메트리 동의 다이얼로그(최초 1회, 기본 모두 꺼짐 = 미수집)
            if (!settings.TelemetryConsentAsked)
                new TelemetryConsentWindow(settings).Show();

            // 시작 시 백그라운드 업데이트 확인(비침습: 발견 시 트레이 메뉴 라벨만 갱신)
            _ = RunUpdateCheckAsync(userInitiated: false);
        };
        app.Run();
    }

    /// <summary>
    /// 이 PC의 사설대역 IPv4 주소(LAN 접속용). 여러 개면 첫 번째. 없으면 null(→ 호출부는 localhost 사용).
    /// 10.x / 172.16–31.x / 192.168.x 만 후보로 삼아 공인/링크로컬 주소를 배제한다.
    /// </summary>
    private static string? LocalLanIPv4()
    {
        try
        {
            foreach (var ip in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
            {
                if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                var b = ip.GetAddressBytes();
                var isPrivate =
                    b[0] == 10 ||
                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168);
                if (isPrivate) return ip.ToString();
            }
        }
        catch
        {
            // 주소 조회 실패 시 localhost 폴백
        }
        return null;
    }

    /// <summary>파일명으로 쓸 수 없는 문자를 '_'로 치환한다.</summary>
    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name.Trim();
    }

    /// <summary>
    /// 개명(LyricsX→Musebase) 데이터 이전: 구 폴더(%LOCALAPPDATA%\LyricsX)가 있고
    /// 새 폴더가 없으면 통째로 이동해 설정·캐시·로그를 보존한다.
    /// </summary>
    private static void MigrateLegacyAppData()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var oldDir = Path.Combine(local, "LyricsX");
            var newDir = Path.Combine(local, "Musebase");
            if (Directory.Exists(oldDir) && !Directory.Exists(newDir))
                Directory.Move(oldDir, newDir);
        }
        catch
        {
            // 이전 실패(구 앱 실행 중 등) 시 새 폴더로 클린 시작 — 구 폴더는 그대로 남는다.
        }
    }

    /// <summary>런타임 생성 트레이 아이콘: 녹색 원 + "M" (전용 .ico 추후)</summary>
    private static System.Drawing.Icon CreateTrayIcon()
    {
        using var bmp = new System.Drawing.Bitmap(32, 32);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);
        using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x1D, 0xB9, 0x54));
        g.FillEllipse(brush, 1, 1, 30, 30);
        using var font = new System.Drawing.Font("Segoe UI", 17, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
        using var format = new System.Drawing.StringFormat
        {
            Alignment = System.Drawing.StringAlignment.Center,
            LineAlignment = System.Drawing.StringAlignment.Center,
        };
        g.DrawString("M", font, System.Drawing.Brushes.White, new System.Drawing.RectangleF(0, 1, 32, 32), format);
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}

/// <summary>경량 파일 로그 (%LOCALAPPDATA%\Musebase\app.log)</summary>
internal static class Log
{
    private static readonly string LogPath = InitPath();
    private static readonly object Sync = new();

    private static string InitPath()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Musebase");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "app.log");
    }

    public static void Write(string message)
    {
        lock (Sync)
        {
            try
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
                // 로그 실패는 무시
            }
        }
    }
}

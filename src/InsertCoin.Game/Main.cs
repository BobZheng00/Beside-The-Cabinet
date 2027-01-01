using System.Diagnostics;
using Godot;
using InsertCoin.Adapters;
using InsertCoin.Core;
using InsertCoin.Game.App;
using InsertCoin.Game.Cabinet;
using InsertCoin.Game.Companion;
using InsertCoin.Game.Desktop;
using InsertCoin.Game.Skins;
using InsertCoin.Mind;

namespace InsertCoin.Game;

/// <summary>
/// Composition root and main loop: Steam check every 5 s, LeetCode every 60 s (or on CHECK), everything fed through
/// the ledger, events handed to the director, state saved on every change.
/// Debug builds add a dev console: F1/F2/F3 solve Easy/Medium/Hard, F5 fake game on/off, F6 time ×60,
/// F7 AFK on/off, F9 wipe state.
/// User args (after "--"): --data=DIR uses another profile folder, --no-steam ignores Steam,
/// --script=easy@2,hard@4,game@6,warp@6,afk@30,check@8,wipe@0,moment:cheer@3 plays dev actions at the given seconds.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public partial class Main : Node2D
{
    private static readonly TimeSpan CheckCooldown = TimeSpan.FromSeconds(10);
    // Frames per second. Something on the cabinet always moves (lights, glows, the companion), so the window is
    // redrawn all the time: full pace when someone may be watching, a slow one while a game runs or to save energy.
    private const int FullPace = 60, SlowPace = 15;
    private static readonly string DefaultDataDir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "InsertCoin");

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Rules _rules = new();
    private Ledger _ledger = null!;
    private LedgerState _state = null!;
    private JsonFileStore<LedgerState> _stateStore = null!;
    private SettingsFile _settingsFile = null!;
    private ITaskSource _tasks = null!;
    private IGameDetector _games = null!;
    private CabinetView _cabinet = null!;
    private Stool _stool = null!;
    private readonly Random _random = new();
    private TimeSpan _livelyUntil;
    private Director _director = null!;
    private DesktopWindow _window = null!;
    private TrayIcon _tray = null!;
    private Onboarding _onboarding = null!;
    private AudioBank _audio = null!;
    private AlertTicket _ticket = null!;
    private MusicApp _musicApp = null!;
    private CrtOs _crt = null!;
    private string? _devMarquee;
    private object? _carrier;                               // what a pull on the cabinet is carrying: a memo, or the screen's system
    private Reminders _reminders = null!;
    private KeyStore _elsewhereKeys = null!;                // where reminders go besides the cabinet: addresses and tokens, encrypted
    private Calendars _calendars = null!;
    private SettingsWindow? _settingsWindow;
    private Welcome? _welcome;
    private Intro? _intro;
    private TimeSpan _introEnded = TimeSpan.FromHours(-1);
    private bool _recording;                                // a clip of a whole screen (clip.ps1 -Resolution): the cabinet's window is that size
    private Texting _texting = null!;
    private ChalkboardSign _sign = null!;
    private TimeSpan _signLingers;                          // the last mission ticked: the sign stands until then, for its tick to be seen
    private static readonly System.Net.Http.HttpClient Couriered = new() { Timeout = TimeSpan.FromSeconds(15) };
    private System.Threading.Mutex? _singleInstance;

    private TimeSpan? _lastTick;                            // none before this run's first check: a session saved open spends nothing for the start-up
    private DateTimeOffset _lastSave, _lastCheck = DateTimeOffset.MinValue, _nextPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _lastJoypad = DateTimeOffset.MinValue;
    private int _backoffSeconds = 60;
    private int _leetCodeOn;                                // how many times LeetCode has been turned on to earn: a poll asked before the latest doesn't set the next one's wait
    private bool _polling, _noSteam, _linkDown;
    private bool _devGame, _devWarp, _devAfk;
    private bool _displayOff, _alarm;                       // as last logged
    private (long Left, long Earned)? _shownInGame;         // the time left last shown in a game being played, and what was earned by then

    public override void _Ready()
    {
        var args = OS.GetCmdlineUserArgs().Select(a => a.TrimStart('-').Split('=', 2)).ToDictionary(a => a[0], a => a.Length > 1 ? a[1] : "");
        var dataDir = args.TryGetValue("data", out var dir) && dir.Length > 0 ? dir : DefaultDataDir;
        Paper.OffScreen = args.ContainsKey("offscreen");
        // One copy for the player at a time. A hidden test run (--offscreen) runs beside theirs instead, on a profile of
        // its own, and leaves their tray, notices, talk key, mouse and microphone alone.
        var ownProfile = !Path.GetFullPath(dataDir).TrimEnd('\\', '/').Equals(DefaultDataDir, StringComparison.OrdinalIgnoreCase);
        if (Paper.OffScreen)
        {
            if (!ownProfile)
            {
                GD.PrintErr("Main: a test run (--offscreen) needs a profile of its own (--data); it quits");
                GetTree().Quit();
                return;
            }
            GD.Print($"Main: a test run, beside any other copy (no single-instance lock), on its own profile {dataDir}");
        }
        else
        {
            // --lock=NAME (dev, on a profile of its own only): a lock apart from the player's, for stand-ins of their app in tests
            var lockName = ownProfile && args.TryGetValue("lock", out var apart) && apart.Length > 0 ? $"InsertCoin.Cabinet.{apart}" : "InsertCoin.Cabinet";
            _singleInstance = new System.Threading.Mutex(true, lockName, out var first);
            if (lockName != "InsertCoin.Cabinet")
                GD.Print($"Main: a copy for tests, holding a lock of its own ({lockName}), never the player's");
            if (!first)
            {
                GD.Print("Main: another copy is running; this one quits");
                GetTree().Quit();
                return;
            }
        }
        // --test-run (every test script passes it, hidden or not): a test copy, whose defaults keep it muted
        var testRun = Paper.OffScreen || args.ContainsKey("test-run");
        if (testRun)
            ModelFiles.Cache = Path.Combine(dataDir, "models");    // a release build unpacks its models into the test's profile, never the player's cache
        _settingsFile = new SettingsFile(new JsonFileStore<AppSettings>(Path.Combine(dataDir, "settings.json")), testRun);
        if (_settingsFile.Unreadable)
            GD.Print($"Main: settings.json couldn't be read, so it was set aside and {(testRun ? "a test run's" : "the")} defaults used, sounds {(_settingsFile.Now.Muted ? "muted" : "on")}");
        _stateStore = new JsonFileStore<LedgerState>(Path.Combine(dataDir, "state.json"));
        _rules = RulesOf(_settings);
        _state = _stateStore.Load() ?? LedgerState.New(DateTimeOffset.Now, _rules);
        // a profile not set up yet has missions from its first run on; one set up before them has none, as has one whose
        // first run was the cabinet's own (a LeetCode name and no choice of what earns: it never sees the welcome either)
        if (_state.Missions is null && !_settings.SetUp && (_settings.LeetCodeEarns is not null || string.IsNullOrWhiteSpace(_settings.Username)))
        {
            _state = _state with { Missions = new MissionProgress() };
            _stateStore.Save(_state);                       // kept at once: killed before the next save, the profile would come back set up without them
        }
        _ledger = new Ledger(_rules);
        _tasks = testRun ? new StandInLeetCode() : new LeetCodeSource(new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) });     // no test ever asks leetcode.com
        _games = args.ContainsKey("no-steam") ? new NoGames() : new SteamDetector(new WindowsSteamRegistry(), _settings.IgnoredSteamAppIds);

        var skin = CabinetSkin.Load(_settings.Skin);
        GetWindow().ContentScaleSize = (Vector2I)skin.Canvas;      // one canvas unit = one viewport unit, whatever the skin's size
        _cabinet = new CabinetView();
        AddChild(_cabinet);
        _cabinet.Build(skin);
        _audio = new AudioBank();
        AddChild(_audio);
        _audio.Build(_settings.Muted);
        _ticket = new AlertTicket();
        AddChild(_ticket);
        _window = new DesktopWindow();
        AddChild(_window);
        _window.Build(skin.Layers["base"], skin.Scale, skin.Canvas);
        _cabinet.Memos.WindowScale = () => _window.WindowScale;

        _stool = new Stool();
        AddChild(_stool);
        MoveChild(_stool, _cabinet.GetIndex() + 1);           // drawn over the cabinet art, under everything else
        _stool.Build(dataDir, _settingsFile, _cabinet, _window,
                     situation: () => Situation.Describe(_state, _rules, DateTimeOffset.Now),
                     lively: Lively);
        _director = new Director(_cabinet, () => _stool.Her, _audio, _ticket, () => _rules, () => _settings.InGameTickets);
        _stool.Focus.TimeFocused += time => Apply(new Focused(time));      // focus pays by the minute, at once
        _stool.PayActivity = (name, size, share) => Apply(new ActivityDone(name, size, share)).OfType<ActivityPaid>().FirstOrDefault()?.Paid;
        _stool.PaidToday = name => _state.Today?.Activities.GetValueOrDefault(name) ?? 0;
        _stool.DayOf = moment => GameCalendar.DayOf(moment, _rules);
        _stool.Ledger = () => _state;
        _stool.Rules = () => _rules;
        _stool.RulesChanged = UseRules;
        _stool.MissionDone = Did;
        _reminders = new Reminders(_stool.Store, _ticket, _audio, () => _settings, _stool.Remind);
        _elsewhereKeys = new KeyStore(Path.Combine(dataDir, "companion", "reminders.bin"));
        _calendars = new Calendars(_stool.Store, new KeyStore(Path.Combine(dataDir, "companion", "calendars.bin")));
        _reminders.Sent += SendOut;
        // where the player is goes by their input, a game pad's too; what reaches them away goes to their phone
        _stool.Idle = Idle;
        _stool.TextOut = Text;
        _stool.CanText = () => _settings.ReminderElsewhere.Any;
        // texting with her on Telegram: a bot already paired (or set up before pairing existed, with its chat) is listened to
        _texting = new Texting();
        AddChild(_texting);
        _stool.Phone = _texting;
        _texting.Texted += _stool.Texted;
        _texting.Paired += (token, chat) =>
        {
            _elsewhereKeys.Save((ElsewhereSecrets.FromJson(_elsewhereKeys.Load()) with { TelegramToken = token, TelegramChat = chat }).ToJson());
            SaveSettings(_settings with { ReminderElsewhere = _settings.ReminderElsewhere with { Telegram = true } });
            _ = _stool.SayHello();
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.RefreshPage("phone");
        };
        if (_settings.ReminderElsewhere.Telegram && ElsewhereSecrets.FromJson(_elsewhereKeys.Load()) is { TelegramToken: { } bot, TelegramChat: { } chat })
            _texting.Use(bot, chat);
        _crt = new CrtOs();
        AddChild(_crt);
        _musicApp = new MusicApp(_stool.Music, _stool.Focus, _settingsFile);
        _crt.Build(_cabinet.Screen, [new FocusApp(_stool.Focus), new DoneApp(_stool.Activities, name => _state.Today?.Activities.GetValueOrDefault(name) ?? 0, _stool.LogFromScreen),
                                     _musicApp, new MemosApp(_stool.Memos), new AgendaApp(_stool.Store, _stool.OpenAgenda), new SettingsApp(() => OpenSettings(null))],
                   _settings.CrtApps, order => SaveSettings(_settings with { CrtApps = order }),
                   // the tray's switches, read afresh as the bar draws: a change anywhere shows on it
                   [new CrtOs.Switch("MUTE SOUNDS", () => _settings.Muted, SetMuted, CrtOs.Speaker),
                    new CrtOs.Switch("VOICE", () => _settings.Voice, _stool.SetVoice, CrtOs.Speech),
                    new CrtOs.Switch("CONVERSATION", () => _stool.Conversing, _stool.Converse, CrtOs.Microphone)],
                   () => _window.WindowScale, () => _settings.Size != "L", _cabinet.Skin.Canvas);     // the home screen lifts on S and M (#149)
        _crt.Pointing = name => _cabinet.Marquee.Show(name ?? _devMarquee);        // the button under the pointer, lit on the marquee
        // a focus session counts down on the readout; what she would say in a full-screen game comes as a ticket
        _stool.Focus.Changed += () => _cabinet.Screen.Focus = _stool.Focus.Readout();
        _stool.Notice += (title, line) => _ticket.Show(title, line, 10);
        _stool.Ticket = _ticket;
        _window.Hover += p =>
        {
            var under = p is { } c && _crt.Covers(c) ? null : p;      // the lifted screen is over what is below it
            _cabinet.HoverCheck(under is { } q && _cabinet.HitsCheck(q));
            _stool.Memos.Hover(under);
            _crt.Hover(p);
        };
        // carried by hand: memos (off the slot, onto the side, off the cabinet), and on the screen, a swipe or an app being moved
        _window.Grabs = p => !_crt.Covers(p) && _stool.Memos.Grabs(p) || _crt.Grabs(p);
        _window.Pressed += _crt.Pressed;
        _window.Released += _crt.Released;
        _window.CarryStarted += p =>
        {
            if (!_crt.Covers(p) && _stool.Memos.Grabs(p))
            {
                _carrier = _stool.Memos;
                _stool.Memos.Take(p, p);
            }
            else
            {
                _carrier = _crt;
                _crt.CarryStarted(p);
            }
        };
        _window.Carried += p =>
        {
            if (_carrier == _stool.Memos)
                _stool.Memos.Carry(p);
            else if (_carrier == _crt)
                _crt.Carried(p);
        };
        _window.Dropped += p =>
        {
            if (_carrier == _stool.Memos)
                _stool.Memos.LetGo(p);
            else if (_carrier == _crt)
                _crt.Dropped(p);
            _carrier = null;
        };
        _window.AlsoSolid = p => _stool.Hits(p) || _crt.Covers(p);       // the screen, lifted out over her
        _window.PressedElsewhere += _crt.Away;
        _window.Covered = p => _stool.Memos.Covers(p) || _stool.Her?.BubbleCovers(p) == true;     // a memo's sheet, or her bubble, over the cabinet
        _window.Bubble = () => _stool.Her?.BubbleWindow ?? 0;
        _stool.OverBubble = rect => _crt.Covers(rect) || _cabinet.Memos.CardCovers(rect);     // drawn over her bubble when it was in the cabinet's window
        _window.KeepsMouse = _stool.Typing;
        _window.Clicked += p =>
        {
            if (_crt.Lifted)
            {
                // on the lifted screen it is its; a memo on the cabinet opens and the screen stays up; anywhere else it settles back
                if (_crt.Covers(p) || !_stool.Memos.Clicked(p))
                    _crt.Clicked(p);
                return;
            }
            if (_cabinet.HitsCheck(p))
                _cabinet.PressCheck();
            else if (_stool.Memos.Clicked(p))
                return;                                     // a memo on the cabinet opens to read
            else if (_crt.Clicked(p))
                return;                                     // the screen's small system
            else if (_stool.Her?.Hits(p) == true)
                _stool.Clicked();
        };
        _window.RightClicked += () => _tray.ShowMenu(DisplayServer.MouseGetPosition());     // the tray's own menu, at the pointer
        _cabinet.CheckPressed += OnCheck;
        _recording = args.ContainsKey("full-window");
        if (!_recording)
            ApplySize();
        PlaceWindow();
        _window.SetTopmost(_settings.AlwaysOnTop);
        _sign = new ChalkboardSign();
        AddChild(_sign);
        _sign.Build(_cabinet.Skin.Canvas, () => _settings.SignSlide, slide => SaveSettings(_settings with { SignSlide = slide }));
        _sign.Opened += OpenMission;
        _cabinet.Screen.WaitedOut += UpdateSign;            // the last missions' flashes shown: it may fold
        _sign.PutAway += _ =>
        {
            SaveSettings(_settings with { SignPutAway = true });
            GD.Print("Main: the sign is put away, until the tray brings it back");
        };

        _tray = new TrayIcon();
        AddChild(_tray);
        _tray.Build(_settings.Muted, _settings.Voice);
        _settingsFile.Changed += () =>
        {
            _tray.Sync(_settings.Muted, _settings.Voice);   // flipped in Settings too
            if (_settings.Earning != _rules.Earns)
            {
                if (_settings.Earning.Any != _rules.Earns.Any)
                    _cabinet.Screen.DropWaiting("mission");     // CLEARED or +15 MIN still to come no longer fits the mode; what it pays now follows
                var was = _rules.Earns.Any;
                UseEarning();
                if (_rules.Earns.Any && !was)
                    Tick();                                 // play time back: missions cleared without it are paid now, not at the next check
            }
            _tray.ShowMissions(MissionsLeft());             // EARN A CREDIT back with play time
            UpdateSign();                                   // put away, or a mode switched
        };
        UseEarning();
        _tray.MutedChanged += SetMuted;
        _tray.VoiceChanged += _stool.SetVoice;
        _tray.ConversationChanged += _stool.Converse;
        _stool.ConversingChanged += _tray.SetConversation;
        _stool.MicChanged += on => _cabinet.Screen.Mic = on;
        _tray.Settings += () => OpenSettings(null);
        // the sign put away stands up again; already up, the full list opens in Settings
        _tray.Missions += () =>
        {
            if (!_settings.SignPutAway)
            {
                OpenSettings("missions");
                return;
            }
            SaveSettings(_settings with { SignPutAway = false });
            GD.Print("Main: the sign stands again, from the tray");
        };
        _tray.Characters += () => OpenSettings("characters");
        _stool.OpenSettings += OpenSettings;
        _stool.SettingsChanged += page =>
        {
            if (!IsInstanceValid(_settingsWindow))
                return;
            _settingsWindow!.Rename(_stool.HerName(), choosingOn: "characters");     // someone else on the stool, say
            _settingsWindow.RefreshPage(page);
        };
        _tray.Memory += () => _stool.OpenMemory();
        _tray.WriteMemo += _stool.WriteMemo;
        _tray.ChatHistory += _stool.OpenChatHistory;
        _tray.ShowCabinet += () => _window.Rise(4, _settings.AlwaysOnTop);
        _tray.CheckNow += () => _cabinet.PressCheck();
        _tray.Quit += () => { Save(); GetTree().Quit(); };

        _onboarding = new Onboarding(_cabinet.Screen, _tasks, _audio);
        _onboarding.Completed += username =>
        {
            NamePlayer(username);
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.RefreshPage("balance");     // the LeetCode name shown there
        };
        _onboarding.Cancelled += () =>
        {
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.RefreshPage("balance");     // LeetCode ticked there with no name stays unticked
        };
        AddTimer(0.5, _onboarding.Blink);
        // not set up yet: an older profile with a LeetCode name and no LeetCodeEarns (its first run was the cabinet's own)
        // never sees the intro; a first run left after a name was kept on its LeetCode page sees it again
        if (!_settings.SetUp && (_settings.LeetCodeEarns is not null || string.IsNullOrWhiteSpace(_settings.Username)))
            GetTree().CreateTimer(1.0).Timeout += () => PlayIntro(replay: false);

        _cabinet.Tray.Set(_state.Credits);
        AddTimer(5.0, Tick);
        AddTimer(5.0, () =>
        {
            _reminders.Tick(DateTimeOffset.Now);
            // ASK FOR A REMINDER: one set by them or on the agenda, however it came (her reply, upkeep, Memory, a snooze)
            if (_state.Missions is { } missions && !missions.Done.Contains(Missions.AskForAReminder) && _stool.Store.Agenda().Any(p => p.Remind && p.Source is null))
                Did(Missions.AskForAReminder);
        });
        AddTimer(Calendars.Every.TotalSeconds, () => _ = _calendars.Sync());
        GetTree().CreateTimer(3).Timeout += () => _ = _calendars.Sync();     // soon after starting: the agenda in step
        AddTimer(1.0, RefreshScreen);
        AddTimer(5.0, () => { if (DateTimeOffset.Now >= _nextPoll) Poll(); });
        Tick();
        Poll();
        if (args.ContainsKey("diag"))
            AddTimer(2.0, () =>
            {
                var screen = DisplayServer.WindowGetCurrentScreen();
                GD.Print($"diag screen={screen} scale={DisplayServer.ScreenGetScale(screen)} dpi={DisplayServer.ScreenGetDpi(screen)} " +
                         $"screenSize={DisplayServer.ScreenGetSize(screen)} screenPos={DisplayServer.ScreenGetPosition(screen)} " +
                         $"winPos={DisplayServer.WindowGetPosition()} winSize={DisplayServer.WindowGetSize()} " +
                         $"viewport={GetViewport().GetVisibleRect().Size} contentScale={GetWindow().ContentScaleFactor} " +
                         $"stretch={GetViewport().GetStretchTransform().Scale}");
            });
        if (Paper.OffScreen && args.TryGetValue("shots", out var shots))
            AddChild(new TestShots { Folder = shots });
        if (args.TryGetValue("script", out var script))
        {
            // when the script's clock starts: shoot.ps1 times its shots from it too, however long a busy PC took to get here
            File.WriteAllText(Path.Combine(dataDir, "script-started"), "");
            foreach (var step in script.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('@')))
                GetTree().CreateTimer(double.Parse(step[1], System.Globalization.CultureInfo.InvariantCulture)).Timeout += () => Dev(step[0]);
        }
    }

    // ---- Loop ----------------------------------------------------------------------------------------------------

    private void Tick()
    {
        var now = _clock.Elapsed;
        var elapsed = _lastTick is { } last ? (now - last) * (_devWarp ? 60 : 1) : TimeSpan.Zero;
        _lastTick = now;

        var detected = _games.RunningGames();
        _noSteam = detected is null;
        var games = (detected ?? []).ToList();
        if (_devGame)
            games.Add(new RunningGame("dev", "Dev Game"));
        // programs picked as play: the one in front counts, one behind other windows holds its session, none once the player has left
        if (_settings.PlayPrograms.Length > 0)
        {
            if (Presence.DisplayOff != _displayOff)
                GD.Print($"Main: the display is {((_displayOff = !_displayOff) ? "off" : "on")}");
            games.AddRange(PlayProgram.Seen(_settings.PlayPrograms, OpenWindows.FrontProgram(),
                                            () => _state.Session is null ? [] : OpenWindows.RunningPrograms(), _stool.LeftThePc));
        }

        var held = _state.Held;
        Apply(new Tick(games, elapsed, Idle()));
        if (_state.Held && !held)
            GD.Print("Main: the session is held, its program behind another window");
        else if (held && _state.Session is not null && !_state.Held)
            GD.Print("Main: the session goes on, its program in front");
        _tray.ShowMissions(MissionsLeft());                 // a mission cleared, their voice changed: not settings
        UpdateSign();                                       // and the first run over
        // while playing every minute; otherwise every ten, for the day's record (when the player was about)
        if (DateTimeOffset.Now - _lastSave > TimeSpan.FromMinutes(_state.Session is not null ? 1 : 10))
            Save();
        SaveWindowPosition();
    }

    private async void Poll()
    {
        if (_polling)
            return;
        if (!_settings.Earning.LeetCode)                    // off, or no name: LeetCode is never asked
        {
            _nextPoll = DateTimeOffset.Now.AddSeconds(60);
            return;
        }
        _polling = true;
        var user = _settings.Username!;
        var on = _leetCodeOn;
        // after each answer: LeetCode turned off, or another name given, while it was asked, and the answer is no one's now
        bool Stale() => !_settings.Earning.LeetCode || _settings.Username != user;
        try
        {
            // a name new to the cabinet is checked first: one kept on the first run while LeetCode didn't answer, say
            if (_state.Username != user)
            {
                var there = await _tasks.PlayerExistsAsync(user, CancellationToken.None);
                if (Stale())
                    return;
                if (!there)
                {
                    GD.Print($"LeetCode: no player called {user}, so the name is dropped");
                    SaveSettings(_settings with { Username = null });
                    _cabinet.Screen.Flash("NOT FOUND", $"PLAYER {user}".ToUpperInvariant(), 3.0);
                    if (IsInstanceValid(_settingsWindow))
                        _settingsWindow!.RefreshPage("balance");
                    return;
                }
            }
            var recent = await _tasks.FetchRecentAsync(user, CancellationToken.None);
            if (Stale())
                return;
            if (_state.Username != user)
                GD.Print($"LeetCode: {user}'s profile read, {recent.Count} recent solves");
            Apply(_state.Username == user ? new TasksObserved(recent) : new PlayerSet(user, recent));
            _linkDown = false;
            _backoffSeconds = 60;
        }
        catch (TaskSourceUnavailableException e)
        {
            GD.PrintErr($"LeetCode: {e.Message}");
            _linkDown = true;
            _backoffSeconds = Math.Min(_backoffSeconds * 2, 900);
        }
        finally
        {
            _polling = false;
            if (on != _leetCodeOn)
            {
                // LeetCode turned on again while it was asked: asked afresh at the next check, not after this answer's wait
                _backoffSeconds = 60;
                _nextPoll = DateTimeOffset.MinValue;
            }
            else
                _nextPoll = DateTimeOffset.Now.AddSeconds(_backoffSeconds);
            RefreshScreen();
        }
    }

    /// <summary>
    /// LeetCode turned off: it is asked once more, so what was solved before then is still paid, and then the cabinet lets
    /// the name go, so that turned on again later, what was solved meanwhile is seen without pay. If LeetCode doesn't
    /// answer, what was solved since the last poll that it answered goes unpaid (up to a quarter of an hour or more, if
    /// it was already not answering), and so does a solve whose difficulty it couldn't look up then.
    /// </summary>
    private async void LastPoll(string user, DateTimeOffset off)
    {
        try
        {
            var recent = await _tasks.FetchRecentAsync(user, CancellationToken.None);
            if (_settings.Earning.LeetCode)
                return;                                     // on again meanwhile: the polls carry on as before
            Apply(new TasksObserved([.. recent.Where(t => t.AcceptedAt <= off)]));
        }
        catch (TaskSourceUnavailableException e)
        {
            GD.PrintErr($"LeetCode: {e.Message}");
        }
        if (!_settings.Earning.LeetCode)
            _state = _state with { Username = null };
    }

    private void OnCheck()
    {
        if (DateTimeOffset.Now - _lastCheck < CheckCooldown)
            return;
        _lastCheck = DateTimeOffset.Now;
        _audio.Play("check");
        if (!_settings.Earning.LeetCode)
        {
            _cabinet.Screen.Flash("CHECK", "ALL UP TO DATE", 1.5);      // nothing to ask: LeetCode doesn't earn
            return;
        }
        _cabinet.Screen.Flash("CHECK", "ASKING LEETCODE", 1.5);
        _backoffSeconds = 60;
        Poll();
    }

    private IReadOnlyList<LedgerEvent> Apply(LedgerInput input)
    {
        var result = _ledger.Step(_state, input, DateTimeOffset.Now);
        _state = result.State;
        _stool.GameRunning = Gaming;                        // her voice and its training give the game the graphics card; focus isn't paid for game time
        if (result.Events.Count > 0)
            Lively(6);
        foreach (var e in result.Events)
        {
            var session = e switch
            {
                SessionStarted s => $"a session starts: {string.Join(" + ", s.GameNames)}",
                SessionEnded s => $"the session ends: {string.Join(" + ", s.Receipt.GameNames)}, {s.Receipt.PlayedMs / 1000} s played",
                Paused => "the session pauses, the player away from the keyboard",
                Resumed => "the session goes on",
                FocusPaid f => $"focus pays for {f.FocusedMs / 1000} s focused",
                MissionCleared c => $"the mission {c.Mission.Title} is cleared",
                MissionPaid p => $"the mission {p.Mission.Title} pays {p.Paid.EarnedMs / 60_000} min, {p.Paid.DebtPaidMs / 60_000} of it to a debt " +
                                 $"({_state.Missions?.Paid.Count} paid in all)",
                _ => null,
            };
            if (session is not null)
                GD.Print($"Main: {session}");
            _director.Play(e);
        }
        if (result.Events.Any(e => e is MissionCleared or MissionPaid))
        {
            if (!MissionsLeft() && _sign.Up)                // a sign already folded isn't stood up again for a late one
            {
                _signLingers = _clock.Elapsed + SignLinger;
                GetTree().CreateTimer(SignLinger.TotalSeconds + 0.1).Timeout += UpdateSign;
            }
            UpdateSign();
            if (IsInstanceValid(_settingsWindow))
                Callable.From(() => _settingsWindow?.RefreshPage("missions")).CallDeferred();     // not while a page is being made (Memory's, say)
        }
        _stool.Witness(result.Events, _rules);
        _stool.Record(_state);
        if (Lines.Remark(result.Events, _state, _rules, _random, DateTimeOffset.Now) is { } remark)
            _stool.Hand(remark);                            // in her own words, once she is free
        // Moments worth seeing rise above other windows for a few seconds — never over a running game.
        if (!Gaming && _rules.Earns.Any && result.Events.Any(e => e is CoinsEarned or FocusPaid or ActivityPaid or StreakStar or SessionEnded or Faded))
            _window.Rise(6, _settings.AlwaysOnTop);
        if (result.Events.Count > 0 || input is PlayerSet)
            Save();
        RefreshScreen();
        return result.Events;
    }

    // ---- Presentation ----------------------------------------------------------------------------------------------

    private void RefreshScreen()
    {
        var s = _state;
        var balance = _rules.Earns.Any;                     // no play time: nothing of a balance shows, and the screen shows the clock
        // Between 5 s ticks, run the clock locally so the countdown moves every second, as the next tick will spend it.
        var since = _lastTick is { } tick ? _ledger.SpentSince(s, (_clock.Elapsed - tick) * (_devWarp ? 60 : 1), DateTimeOffset.Now) : 0;
        var left = s.TimeLeftMs(_rules);
        var shownLeft = Math.Max(0, left - since);
        var shownDebt = s.DebtMs + (left == 0 ? (long)(since * _rules.DebtMultiplier) : 0);
        // the time left never goes up in a game (played, paused, held or unseen), nor at the check that ends it, unless
        // something was earned (or a mission paid) meanwhile: logged, for the smoke suite to catch
        var earned = (s.Today?.EarnedMs ?? 0) + (s.Missions?.Paid.Count ?? 0);
        if (_shownInGame is { } last && balance && shownLeft > last.Left && earned == last.Earned)
            GD.Print($"Main: the time left shown went up in a game, from {last.Left} to {shownLeft} ms");
        _shownInGame = s.Session is not null ? (shownLeft, earned) : null;

        _cabinet.Screen.Show(new ScreenState
        {
            TimeLeftMs = shownLeft,
            DebtMs = shownDebt,
            Credits = s.Credits,
            Fuel = Math.Max(0, s.FuelMs - since) / (float)_rules.TokenMs,
            Streak = GameCalendar.CurrentStreak(s, DateTimeOffset.Now, _rules),
            BestStreak = s.BestStreak,
            Playing = Gaming,                               // held behind another window, the screen is as with no game (a focus countdown shows)
            Status = StatusLine(),
            TodayEarnedMs = s.Today?.EarnedMs ?? 0,
            TodayCapMs = s.Today?.CapMs ?? 0,
            TodayFocusedMs = s.Today?.FocusedMs ?? 0,
            TodayPlayedMs = s.Today?.PlayedMs ?? 0,
            Initials = _settings.Initials,
            Earn = _rules.Earns switch                      // the attract screen's call, naming only what earns
            {
                { Focus: true, LeetCode: true } => "FOCUS OR SOLVE",
                { Focus: true } => "FOCUS TO EARN",
                { LeetCode: true } => "SOLVE TO EARN",
                { Activities: true } => "GET THINGS DONE",
                _ => "",
            },
            PlayTime = balance,
        });
        var mood = !balance ? TrayMood.Fine : shownDebt > 0 && shownLeft == 0 ? TrayMood.Debt : shownLeft < 15 * 60_000 ? TrayMood.Low : TrayMood.Fine;
        var streak = GameCalendar.CurrentStreak(s, DateTimeOffset.Now, _rules);
        _tray.Set(mood, !balance ? "Beside the Cabinet" : mood == TrayMood.Debt
            ? $"Beside the Cabinet — {shownDebt / 60_000} min owed ({s.IouTickets(_rules)} IOU)"
            : $"Beside the Cabinet — {shownLeft / 60_000} min left · {s.Credits} credits" + (streak > 0 ? $" · combo x{streak}" : ""));
        var power = s.Paused ? 0.3f : s.Session is not null ? 1f : 0.7f;
        _cabinet.SetScreenPower(power);
        _stool.Her?.SetScreenLight(power);
        SetPace();
        _cabinet.Printer.SetPartial(shownLeft == 0 && shownDebt > 0 ? shownDebt % _rules.TokenMs / (float)_rules.TokenMs : 0, animate: true);
        var alarm = balance && s.InPlay() && shownLeft == 0;    // out of time in a game being played, not one paused, held or gone
        if (alarm != _alarm)
            GD.Print($"Main: the alarm lights {((_alarm = alarm) ? "go on, out of time in a game" : "go off")}");
        if (alarm)
            _cabinet.Lights.SetModeIfNot(LightMode.Alarm);
        else
            _cabinet.Lights.SetModeIfNot(LightMode.Chase, onlyFrom: LightMode.Alarm);
    }

    private string StatusLine()
    {
        var late = GameCalendar.IsLateNight(_state, DateTimeOffset.Now, _rules);
        var game = _rules.Earns.Any ? _state.Session : null;    // no play time: a game is only noticed, never shown
        if (game is not null && _state.Paused) return "PAUSED - AFK";
        if (game is not null && late) return "LATE NIGHT - PLAY x1.5";
        if (game is not null) return "GAME: " + string.Join(" + ", game.GameNames).ToUpperInvariant();
        if (late) return "PAST BEDTIME";
        if (_noSteam) return "NO STEAM";
        if (!_settings.Earning.LeetCode) return $"PLAYER {_settings.Initials}";
        if (_linkDown) return "LINK DOWN - RETRYING";
        return (_settings.Username ?? "").ToUpperInvariant();
    }

    // ---- Persistence & window ----------------------------------------------------------------------------------------

    private void Save()
    {
        _stateStore.Save(_state);
        _lastSave = DateTimeOffset.Now;
    }

    /// <summary>Small / Medium / Large = 60 / 80 / 100 % of the skin's canvas.</summary>
    private void ApplySize()
    {
        var scale = _settings.Size switch { "S" => 0.6f, "L" => 1.0f, _ => 0.8f };
        var size = (Vector2I)(_cabinet.Skin.Canvas * scale).Round();
        var bottomRight = DisplayServer.WindowGetPosition() + DisplayServer.WindowGetSize();
        DisplayServer.WindowSetSize(size);
        DisplayServer.WindowSetPosition(bottomRight - size);      // grow/shrink from the feet, not the top-left
    }

    /// <summary>A game is being played now: a session, and not one held while its picked program is behind another window.</summary>
    private bool Gaming => _state.Session is not null && !_state.Held;

    /// <summary>Picks the frame rate: slow while a game runs or when saving energy, full otherwise.</summary>
    private void SetPace()
    {
        // Lights and glows animate all the time, so without a cap the window redraws at the monitor's rate.
        var slow = !IsInstanceValid(_intro)                                         // the intro plays at full pace
                   && (Gaming                                                       // a game is being played: stay out of its way
                       || (_settings.EnergySaver && _clock.Elapsed > _livelyUntil));
        Engine.MaxFps = slow ? SlowPace : FullPace;
    }

    /// <summary>Something worth watching is about to happen: full pace for a few seconds even when saving energy.</summary>
    private void Lively(double seconds)
    {
        _livelyUntil = _clock.Elapsed + TimeSpan.FromSeconds(seconds);
        SetPace();
    }

    private void PlaceWindow()
    {
        var size = DisplayServer.WindowGetSize();
        var usable = DisplayServer.ScreenGetUsableRect(DisplayServer.GetPrimaryScreen());
        var fallback = usable.End - size - new Vector2I(40, 80);
        DisplayServer.WindowSetPosition(_settings.WindowX is int x && _settings.WindowY is int y ? new Vector2I(x, y) : fallback);
    }

    private void SaveWindowPosition()
    {
        var pos = DisplayServer.WindowGetPosition();
        if (pos.X != _settings.WindowX || pos.Y != _settings.WindowY)
            SaveSettings(_settings with { WindowX = pos.X, WindowY = pos.Y });
    }

    private AppSettings _settings => _settingsFile.Now;

    private void SaveSettings(AppSettings settings) => _settingsFile.Save(settings);

    public override void _Notification(int what)
    {
        if (what == NotificationWMCloseRequest || what == NotificationPredelete)
        {
            if (_stateStore is not null)
                Save();
            _stool?.Shutdown();
            _singleInstance?.Dispose();
        }
    }

    // ---- Input & dev console -----------------------------------------------------------------------------------------

    public override void _Input(InputEvent e)
    {
        if (e is InputEventJoypadButton || e is InputEventJoypadMotion { AxisValue: > 0.3f or < -0.3f })
            _lastJoypad = DateTimeOffset.Now;
        if (e is InputEventKey { Pressed: true } typed && _onboarding.Active)
        {
            _onboarding.Key(typed);
            return;
        }
        if (e is not InputEventKey { Pressed: true, Echo: false } key)
            return;
        // Esc skips the intro; pressed again as it ends (or soon after), it doesn't quit the app
        if (key.Keycode == Key.Escape && (IsInstanceValid(_intro) || _clock.Elapsed - _introEnded < TimeSpan.FromSeconds(2)))
        {
            _intro?.Skip();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (key.Keycode == Key.Escape && _stool.CloseSlip())
        {
            GetViewport().SetInputAsHandled();
            return;
        }
        if (key.Keycode == Key.Escape)
        {
            Save();
            GetTree().Quit();
            return;
        }
        if (!OS.IsDebugBuild())
            return;
        var action = key.Keycode switch
        {
            Key.F1 => "easy", Key.F2 => "medium", Key.F3 => "hard", Key.F4 => "rest:ask", Key.F5 => "game", Key.F6 => "warp", Key.F7 => "afk", Key.F8 => "standup", Key.F9 => "wipe", Key.F10 => "upkeep",
            _ => null,
        };
        if (action is not null)
            Dev(action);
    }

    private void Dev(string action)
    {
        if (_stool.Dev(action))
            return;
        if (action.StartsWith("musiclink:"))
        {
            _ = _musicApp.Save(action["musiclink:".Length..]);     // musiclink:<link> as if added in the MUSIC app
            return;
        }
        if (action.StartsWith("crt"))
        {
            var parts = action.Split(':');
            switch (parts[0])
            {
                case "crt": _crt.DevOpen(parts.Length > 1 ? parts[1] : null); break;                                // crt opens the system; crt:memos an app
                case "crtclick": _crt.DevClickScreen(new Vector2(float.Parse(parts[1]), float.Parse(parts[2]))); break;   // crtclick:x:y, in the screen's pixels
                case "crtmove": _crt.DevMove(int.Parse(parts[1]), int.Parse(parts[2])); break;                        // crtmove:0:1 moves an app, as carrying it would
                case "crtclose": _crt.Close(); break;
                case "crtaway": _crt.Away(); break;                                                                   // a press away from the lifted screen
                case "crthover": _crt.DevHover(parts.Length > 2 ? new Vector2(float.Parse(parts[1]), float.Parse(parts[2])) : null); break;   // crthover:x:y rests a pretend pointer there; crthover:off
            }
            return;
        }
        if (action.StartsWith("marquee:"))
        {
            _devMarquee = action["marquee:".Length..].Replace('_', ' ') is var text and not "off" ? text : null;      // marquee:words lit on the marquee at rest; marquee:off
            return;
        }
        if (action == "settings" || action.StartsWith("settings:"))
        {
            OpenSettings(action.Length > "settings:".Length ? action["settings:".Length..] : null);     // settings:page opens it at that page
            return;
        }
        if (action.StartsWith("welcomedo:"))                // welcomedo:label[:value]: as settingsdo, on the welcome
        {
            var parts = action["welcomedo:".Length..].Replace('_', ' ').Split(':', 2);
            if (IsInstanceValid(_welcome))
                _welcome!.DevDo(parts[0], parts.Length > 1 ? parts[1] : null);
            return;
        }
        if (action.StartsWith("settingsdo:"))
        {
            // settingsdo:label presses the button or flips the tick with that text on the page showing; settingsdo:label:value
            // sets the choice (by number) or the field after the label
            var parts = action["settingsdo:".Length..].Replace('_', ' ').Split(':', 2);
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.DevDo(parts[0], parts.Length > 1 ? parts[1] : null);
            return;
        }
        if (action.StartsWith("settingsscroll:"))         // settingsscroll:600 scrolls the page showing that far down
        {
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.DevScroll(int.Parse(action["settingsscroll:".Length..]));
            return;
        }
        if (action.StartsWith("settingshover:"))          // settingshover:label rests the pointer on that control, so its hover tip shows
        {
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.DevHover(action["settingshover:".Length..].Replace('_', ' '));
            return;
        }
        if (action == "settingsup")                         // on a page below a page, its way back up (top left)
        {
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.DevUp();
            return;
        }
        if (action.StartsWith("settingsat:"))               // settingsat:1366x768 lays the window out as on a screen that size, at 100%; settingsat:1080x1920x175 at 175%
        {
            var size = action["settingsat:".Length..].Split('x');
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.DevScreen(new Vector2I(int.Parse(size[0]), int.Parse(size[1])), size.Length > 2 ? int.Parse(size[2]) / 100f : 1);
            return;
        }
        if (action == "settingsclose")                      // as the window's X, with what Memory can't save stopping the first
        {
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.EmitSignal(Window.SignalName.CloseRequested);
            return;
        }
        if (action == "settingswidths")                     // logs any page made so far that is wider than its room
        {
            if (IsInstanceValid(_settingsWindow))
                _settingsWindow!.DevWidths();
            return;
        }
        if (action.StartsWith("type:"))
        {
            foreach (var c in action["type:".Length..])
                _onboarding.Key(new InputEventKey { Pressed = true, Unicode = c });
            return;
        }
        if (action.StartsWith("remind:"))                   // remind:text goes off now, as the reminder settings' "Try it"
        {
            _reminders.Try(action["remind:".Length..].Replace('_', ' '), DateTimeOffset.Now);              // underscores for spaces
            return;
        }
        if (action.StartsWith("pastplan:") && action.Split(':', 3) is [_, var ago, var thing])
        {
            // pastplan:minutes:text puts something on the agenda that ended that many minutes ago (told about yesterday)
            var ended = DateTimeOffset.Now.AddMinutes(-double.Parse(ago, System.Globalization.CultureInfo.InvariantCulture));
            _stool.Store.AddPlan(thing.Replace('_', ' '), ended, allDay: false, before: null, ended.AddDays(-1), null);
            return;
        }
        if (action.StartsWith("calendar:"))                 // calendar:URL links a calendar named Test (a local test server's .ics)
        {
            _calendars.Add(new CalendarLink("Test", "link", action["calendar:".Length..]));
            return;
        }
        if (action.StartsWith("ticketpress:"))              // ticketpress:0 presses the showing ticket's first button (Snooze), 1 the next (OK)
        {
            _ticket.DevPress(int.Parse(action["ticketpress:".Length..]));
            return;
        }
        if (action.StartsWith("menupress:"))                // menupress:Voice presses the entry of the menu (hers and the tray's) that starts with that text
        {
            var entry = action["menupress:".Length..].Replace('_', ' ');
            GD.Print(_tray.DevPress(entry) ? $"Menu: pressed {entry}" : $"Menu: no entry {entry}");
            return;
        }
        if (action.StartsWith("telegramat:"))
        {
            // telegramat:http://127.0.0.1:port talks to a stand-in Telegram, so that no real bot is needed; listening starts again there
            Telegram.Server = action["telegramat:".Length..];
            if (ElsewhereSecrets.FromJson(_elsewhereKeys.Load()) is { TelegramToken: { } bot, TelegramChat: var chat } && _settings.ReminderElsewhere.Telegram)
                _texting.Use(bot, chat);
            return;
        }
        if (action.StartsWith("paircode:"))                 // paircode:CODE: the next pairing code, for a stand-in Telegram to send back
        {
            Texting.DevCode = action["paircode:".Length..];
            return;
        }
        if (action.StartsWith("elsewhere:"))
        {
            // elsewhere:http://127.0.0.1:port points ntfy (topic "test") and the webhook (/hook) at a local test server
            var server = action["elsewhere:".Length..];
            SaveSettings(_settings with { ReminderElsewhere = new Elsewhere { Ntfy = true, NtfyServer = server, Webhook = true } });
            _elsewhereKeys.Save(new ElsewhereSecrets { NtfyTopic = "test", WebhookUrl = server + "/hook" }.ToJson());
            return;
        }
        if (action == "missions")                           // missions on this profile, as on a new one (a test profile is set up already)
        {
            _state = _state with { Missions = _state.Missions ?? new MissionProgress() };
            Save();
            _tray.ShowMissions(MissionsLeft());
            UpdateSign();
            GD.Print($"Main: missions left: {string.Join(", ", Missions.Left(_state.Missions, _rules.Earns, _stool.VoiceExtra).Select(m => m.Title))}");
            return;
        }
        if (action.StartsWith("mission:"))                  // mission:hello as if the player did what it asks (ai, hello, credit, reminder, memory, voice)
        {
            Apply(new MissionDone(action["mission:".Length..]));
            return;
        }
        // the chalkboard sign: sign logs it, signclick:credit clicks a mission's line, signaway puts it away from its menu,
        // signlift lifts it off the desk, signslide:120 slides it that many pixels (less is nearer), signwords:zh (or ja) chalks test lines
        switch (action.Split(':', 2) is [var sign, var rest] ? (sign, rest) : (action, ""))
        {
            case ("sign", _): _sign.DevLog(); return;
            case ("signclick", var mission): _sign.DevClick(mission); return;
            case ("signaway", _): _sign.DevMenu(); return;
            case ("signlift", _): _sign.DevDrag(new Vector2I(0, -240)); return;
            case ("signslide", var by): _sign.DevDrag(new Vector2I(int.Parse(by), 0)); return;
            case ("signwords", var language): _sign.DevWords(language); return;
        }
        if (action.StartsWith("focuspaid:"))
        {
            // focuspaid:minutes pays as a focus part of that length would
            Apply(new Focused(TimeSpan.FromMinutes(double.Parse(action["focuspaid:".Length..], System.Globalization.CultureInfo.InvariantCulture))));
            return;
        }
        if (action.StartsWith("bedtime:"))
        {
            // bedtime:HHMM sets the player's bedtime, for today too (as if it had been set yesterday)
            var bedtime = action["bedtime:".Length..].Insert(2, ":");
            SaveSettings(_settings with { Bedtime = bedtime });
            UseRules();
            _state = _state with { Today = _state.Today! with { Bedtime = _rules.Bedtime } };
            RefreshScreen();
            return;
        }
        if (action.StartsWith("frontprogram:"))
        {
            // frontprogram:C:\path\app.exe: that program's window is in front, and the only one running; frontprogram:behind, it
            // runs on behind another window; frontprogram:off, it has closed
            var file = action["frontprogram:".Length..];
            OpenWindows.RunningStandIn = file switch { "" or "off" => null, "behind" => OpenWindows.RunningStandIn, _ => file };
            OpenWindows.FrontStandIn = file is "" or "off" or "behind" ? null : file;
            GD.Print($"Main: the program in front is {OpenWindows.FrontStandIn ?? "none"}, and running {OpenWindows.RunningStandIn ?? "none"}, as a dev action has it");
            Tick();
            return;
        }
        if (action.StartsWith("display:"))
        {
            // display:off, as if Windows had turned the display off; display:on; display:windows asks Windows again
            Presence.DisplayStandIn = action["display:".Length..] switch { "off" => true, "on" => false, _ => null };
            Tick();
            return;
        }
        if (action.StartsWith("remindin:") && action.Split(':', 3) is [_, var after, var what])
        {
            // remindin:seconds:text sets a reminder that far ahead (negative: one missed while the cabinet was closed)
            var at = DateTimeOffset.Now.AddSeconds(double.Parse(after, System.Globalization.CultureInfo.InvariantCulture));
            _stool.Store.AddPlan(what.Replace('_', ' '), at, allDay: false, TimeSpan.Zero, at < DateTimeOffset.Now ? at.AddMinutes(-1) : DateTimeOffset.Now, null);   // set before it came due
            return;
        }
        switch (action)
        {
            case "enter": _onboarding.Key(new InputEventKey { Pressed = true, Keycode = Key.Enter }); break;
            case "player": _onboarding.Start(); break;
            case "welcome": OpenWelcome(); break;                // the first run's welcome, again, on its own
            case "intro": PlayIntro(replay: true); break;        // the intro again, as General's "Replay the intro"
            case "coin": if (IsInstanceValid(_intro)) _intro!.Coin(); break;          // as a click on the intro's coin slots
            case "introskip": if (IsInstanceValid(_intro)) _intro!.Skip(); break;     // the intro's Skip
            case "trayitems": GD.Print($"Tray: {_tray.DevItems()}"); break;      // the tray menu's entries, as they are now
            case "windoworder": GD.Print($"Windows, top first: {_window.DevOrder()}"); break;     // the app's windows as they are stacked on screen
            case "windoworder:dialog": DialogOrder(5); break;      // as windoworder, once a file dialog the app opened is showing
            case "menu": _tray.ShowMenu(DisplayServer.WindowGetPosition() + DisplayServer.WindowGetSize() / 2); break;     // as if she or the cabinet were right-clicked mid-window (a test run never follows the pointer): logs it
            case "menuopen": _tray.ShowMenu(DisplayServer.WindowGetPosition() + DisplayServer.WindowGetSize() / 2, evenInTest: true); break;     // as menu, and shows it (no screenshots until it closes)
            case "ticket": _ticket.Show("5:00 LEFT", "Your last token is burning"); break;
            case "bubbleclick": _stool.Her?.DevClickBubble(); break;       // a click on her bubble's words while it waits on her call
            case "remindertry":                             // the "Try it" on Settings → Notifications → Reminders
                if (IsInstanceValid(_settingsWindow) && _settingsWindow!.PageOf("reminders") is ReminderSettings reminders)
                    reminders.DevTry();
                break;
            case "easy": DevSolve(Difficulty.Easy); break;
            case "medium": DevSolve(Difficulty.Medium); break;
            case "hard": DevSolve(Difficulty.Hard); break;
            case "game": _devGame = !_devGame; Tick(); break;
            case "nextday":
                // as if the night had passed: the next check turns the day (half of the unplayed time fades)
                _state = _state with { Today = _state.Today! with { Day = _state.Today.Day.AddDays(-1) } };
                Tick();
                break;
            case "warp":
                _devWarp = !_devWarp;
                _ledger = new Ledger(_devWarp ? _rules with { MaxTick = TimeSpan.FromMinutes(10) } : _rules);
                _cabinet.Screen.Flash(_devWarp ? "x60" : "x1", "DEV CLOCK", 1.5);
                break;
            case "afk": _devAfk = !_devAfk; Tick(); break;
            case "check": _cabinet.PressCheck(); break;
            case "wipe":
                _state = LedgerState.New(DateTimeOffset.Now, _rules) with { Username = _settings.Username };
                _cabinet.Tray.Set(0);
                Save();
                RefreshScreen();
                break;
        }
    }

    /// <summary>
    /// Dev: logs the windows' order once a file dialog the app opened is showing, however long a busy PC takes to open it,
    /// or says none showed within that many seconds.
    /// </summary>
    private void DialogOrder(double seconds, double waited = 0)
    {
        if (DesktopWindow.DevDialogShowing())
            GetTree().CreateTimer(0.25).Timeout += () => GD.Print($"Windows, top first: {_window.DevOrder()}");    // a moment for it to be stacked
        else if (waited >= seconds)
            GD.Print($"Windows: no file dialog showed within {seconds:0} s");
        else
            GetTree().CreateTimer(0.1).Timeout += () => DialogOrder(seconds, waited + 0.1);
    }

    private void DevSolve(Difficulty difficulty) =>
        Apply(new TasksObserved([new SolvedTask($"dev-{Guid.NewGuid():N}", $"Dev {difficulty} Problem", difficulty, DateTimeOffset.Now)]));

    private sealed class NoGames : IGameDetector
    {
        public IReadOnlyList<RunningGame> RunningGames() => [];
    }

    /// <summary>
    /// LeetCode as a test run sees it, never asking leetcode.com: every player is there with nothing solved, except
    /// "nobody" (there's no such player) and "nolink" (LeetCode doesn't answer).
    /// </summary>
    private sealed class StandInLeetCode : ITaskSource
    {
        public Task<IReadOnlyList<SolvedTask>> FetchRecentAsync(string username, CancellationToken ct) =>
            username == "nolink" ? throw new TaskSourceUnavailableException("a test run's stand-in") : Task.FromResult<IReadOnlyList<SolvedTask>>([]);

        public async Task<bool> PlayerExistsAsync(string username, CancellationToken ct)
        {
            await Task.Delay(500, ct);                      // as if asked
            GD.Print($"LeetCode: a test run's stand-in asked for {username}");
            return username == "nolink" ? throw new TaskSourceUnavailableException("a test run's stand-in") : username != "nobody";
        }
    }

    /// <summary>
    /// A reminder going off, also kept in Windows' notification centre if the player chose that. It reaches their phone
    /// through her (see <see cref="Stool.TextOut"/>): while they are away, or also at the PC if they chose that.
    /// </summary>
    private void SendOut(Notice notice)
    {
        if (_settings.ReminderWindows)
            WindowsNotice.Show(notice.Title, notice.Text);
    }

    /// <summary>A text to the player's phone, through each place on Settings → Connections → Your phone; a place that fails is logged.</summary>
    private async Task Text(Notice notice)
    {
        if (!_settings.ReminderElsewhere.Any)
            return;
        foreach (var (name, error) in await Couriers.Send(Couriered, _settings.ReminderElsewhere, ElsewhereSecrets.FromJson(_elsewhereKeys.Load()), notice))
            if (error is not null)
                GD.PrintErr($"Reaching: could not reach {name}: {error}");
            else
                GD.Print($"Reaching: sent to {name}");
    }

    /// <summary>
    /// How long since the player's last input: keys and the mouse, as Windows counts it, or a game pad (the dev key F7
    /// pretends an hour). A hidden test run never goes by the input of whoever uses this PC: its player is always just here.
    /// </summary>
    private TimeSpan Idle()
    {
        if (_devAfk)
            return TimeSpan.FromHours(1);
        if (Paper.OffScreen)
            return TimeSpan.Zero;
        var sinceJoypad = DateTimeOffset.Now - _lastJoypad;
        var idle = UserActivity.IdleFor();
        return idle < sinceJoypad ? idle : sinceJoypad;
    }

    // ---- Settings ------------------------------------------------------------------------------------------------------

    /// <summary>Opens Settings (tray → Settings…), at <paramref name="page"/> if one is given; open already, it comes forward, at that page.</summary>
    private void OpenSettings(string? page)
    {
        if (IsInstanceValid(_settingsWindow))
        {
            if (page is not null)
                _settingsWindow!.ShowPage(page);
            _settingsWindow!.GrabFocus();
            return;
        }
        _settingsWindow = new SettingsWindow();
        AddChild(_settingsWindow);
        // OPEN MEMORY ticks as Memory is first shown, however it was opened
        SettingsPage[] pages = [.. SettingsPages(), .. _stool.SettingsPages().Select(p => p.Category != SettingsWindow.Memory ? p : p with
        {
            Make = () =>
            {
                Did(Missions.OpenMemory);
                return p.Make();
            },
        })];
        // Settings… opens at the missions while they are listed, else at her AI model
        _settingsWindow.Build(pages, page ?? (pages[0].Id == "missions" ? "missions" : "mind"), _stool.HerName());
        _settingsWindow.Open();
    }

    /// <summary>
    /// The cabinet's pages of the settings: the missions while any are left and not hidden, the cabinet itself, play
    /// time, notifications, and their phone and calendars.
    /// </summary>
    private IEnumerable<SettingsPage> SettingsPages() =>
    [
        .. MissionsLeft() ? [new SettingsPage("missions", SettingsWindow.Missions, "", MissionsPage, Fresh: true)] : Array.Empty<SettingsPage>(),
        new("cabinet", SettingsWindow.General, "", CabinetPage),
        new("balance", SettingsWindow.PlayTime, "", BalancePage),
        new("reminders", SettingsWindow.Notifications, "Reminders", RemindersPage),
        new("checkins", SettingsWindow.Notifications, "Check-ins", CheckInsPage),
        new("quiet", SettingsWindow.Notifications, "Bedtime and quiet hours", QuietPage),
        new("phone", SettingsWindow.Connections, "Your phone", YourPhonePage),
        new("calendars", SettingsWindow.Connections, "Calendars", CalendarsPage),
    ];

    /// <summary>
    /// The first run's questions (see <see cref="Welcome"/>): the player's name, who keeps them company, what earns their
    /// play time and her mind; then the cabinet is theirs, their initials taken from the name. On its own (the dev action
    /// "welcome") she says hello at once; in the intro, which asks them at its close-up, once the cabinet has settled.
    /// The missions come after it.
    /// </summary>
    private Welcome OpenWelcome(bool alone = true)
    {
        if (IsInstanceValid(_welcome))
            return _welcome!;
        _welcome = new Welcome();
        AddChild(_welcome);
        _welcome.Build(_settingsFile, _stool, () => Provider.From(_settings.ChatProtocol, _settings.ChatBaseUrl, _settings.ChatModel) is not null, _tasks);
        _welcome.Done += name =>
        {
            var initials = new string([.. (name ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).Take(3)]);
            SaveSettings(_settings with { SetUp = true, Initials = initials.Length > 0 ? initials : _settings.Initials });
            if (!alone)
                return;
            Welcomed();
            _cabinet.Lights.Burst(LightMode.Celebrate, 2.0);
            _stool.Greet();
        };
        _welcome.Open();
        return _welcome;
    }

    /// <summary>The cabinet greets the player by their initials.</summary>
    private void Welcomed()
    {
        _cabinet.Screen.Flash($"HI {_settings.Initials}", "LET'S PLAY", 3.0);
        _audio.Play("hello");
    }

    /// <summary>
    /// The first run's intro (see <see cref="Intro"/>), its questions asked at the close-up; once the cabinet has settled,
    /// the first run is over (Skip takes the defaults for whatever wasn't answered) and they say hello. A replay (General)
    /// asks nothing, and nobody says hello again.
    /// </summary>
    private void PlayIntro(bool replay)
    {
        if (IsInstanceValid(_intro))
            return;
        // where the cabinet's window is, or in a clip of a whole screen, where it would be at its size (above a taskbar)
        var size = _recording ? (Vector2I)(_cabinet.Skin.Canvas * (_settings.Size switch { "S" => 0.6f, "L" => 1.0f, _ => 0.8f })).Round() : DisplayServer.WindowGetSize();
        var resting = new Rect2I(_recording ? DisplayServer.WindowGetSize() - size - new Vector2I(40, 120) : DisplayServer.WindowGetPosition(), size);
        _crt.Close();                                       // the screen's system (Settings opened from it, lifted out on S and M) back in the cabinet
        _intro = new Intro(_cabinet, () => _stool.Her, _audio, replay ? null : () => OpenWelcome(alone: false), _settings.Initials, resting, _recording);
        AddChild(_intro);
        _window.KeptOnTop = true;                           // with the intro's window and the app's others over it, above other apps' windows
        _window.SetTopmost(true);
        SetPace();                                          // at full pace, even saving energy
        _intro.Landed += Welcomed;
        _intro.Done += () =>
        {
            _intro = null;
            _introEnded = _clock.Elapsed;
            SetPace();
            _window.KeptOnTop = false;
            _window.SetTopmost(_settings.AlwaysOnTop);
            if (replay)
                return;
            if (!_settings.SetUp)
                SaveSettings(_settings with { SetUp = true });      // skipped before the questions: the defaults
            _stool.Greet();
        };
        _intro.Start();
    }

    // ---- Missions (spec 2026-11-08-a-new-player-gets-it.md) ----------------------------------------------------------

    /// <summary>The player did what a mission asks: it ticks, once, and pays while play time is earned (see <see cref="Ledger"/>).</summary>
    private void Did(string mission)
    {
        if (_state.Missions is { } missions && !missions.Done.Contains(mission))
            Apply(new MissionDone(mission));
    }

    /// <summary>Whether any mission is left on the list, as play time is earned now (none for a profile without missions).</summary>
    private bool MissionsLeft() => Missions.Left(_state.Missions, _rules.Earns, _stool.VoiceExtra).Any();

    private static readonly TimeSpan SignLinger = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The chalkboard sign stands after the first run while missions are left, each chalked with what it pays (none under
    /// FREE PLAY), ticked once done; put away, it stays away whatever it would show (spec 2026-11-16-the-chalkboard-sign.md).
    /// </summary>
    private void UpdateSign()
    {
        if (_sign is null)
            return;                                         // settings saved before it's built
        // the last ticked: it stays up a beat, and until the screen has shown what the missions paid
        var up = _settings.SetUp && !IsInstanceValid(_intro) && !_settings.SignPutAway
                 && (MissionsLeft() || _sign.Up && (_clock.Elapsed < _signLingers || _cabinet.Screen.Waits("mission")));
        if (!up || _state.Missions is not { } progress)
        {
            _sign.Fold();
            return;
        }
        var earns = _rules.Earns.Any;
        var minutes = _rules.MissionMs / 60_000;
        _sign.Stand("MISSIONS", earns ? "MIN" : "", [.. Missions.Listed(_rules.Earns).Select(m => progress.Done.Contains(m.Id)
            ? new ChalkboardSign.Line(m.Title, earns && progress.Paid.Contains(m.Id) ? $"+{minutes}" : "", true, null)
            : new ChalkboardSign.Line(m.Title, _stool.VoiceExtra && m.Id == Missions.HearTheirVoice ? "EXTRA" : earns ? $"{minutes}" : "", false, m.Id))]);
    }

    /// <summary>A mission clicked on the sign: where to do it, as the Settings list's buttons go.</summary>
    private void OpenMission(string mission)
    {
        // SAY HELLO without an AI to answer yet goes where one is connected, as CONNECT AN AI does
        var to = mission switch
        {
            Missions.SayHello => _stool.CanAnswer ? "the slip" : "mind",
            Missions.AskForAReminder => "the agenda",
            Missions.ConnectAnAi => "mind",
            Missions.EarnACredit => "balance",
            Missions.OpenMemory => "memory",
            _ => "voice",
        };
        GD.Print($"Main: {mission} opens {to}");
        if (to == "the slip")
            _stool.Clicked();                               // as a click on them
        else if (to == "the agenda")
            _stool.OpenAgenda();
        else
            OpenSettings(to);
    }

    private Control MissionsPage()
    {
        var page = new MissionSettings();
        page.Build(_stool.HerName(), _state.Missions ?? new MissionProgress(), _rules.Earns, _stool.VoiceExtra, _rules.MissionMs);
        page.Open += id =>
        {
            if (id == "agenda")
                _stool.OpenAgenda();
            else
                _settingsWindow?.ShowPage(id);
        };
        return page;
    }

    private Control RemindersPage()
    {
        var page = new ReminderSettings();
        page.Build(ReminderChoices.Of(_settings));
        page.Chosen += choices => SaveSettings(choices.Into(_settings));
        page.TryIt = TryReminder;
        page.Agenda += _stool.OpenAgenda;
        return page;
    }

    private Control CheckInsPage()
    {
        var page = new CheckInSettings();
        page.Build(CheckInChoices.Of(_settings));
        page.Chosen += choices => SaveSettings(choices.Into(_settings));
        return page;
    }

    /// <summary>Bedtime and quiet hours: a bedtime counts from tomorrow (today keeps the one it began with), the hours at once.</summary>
    private Control QuietPage()
    {
        var page = new QuietSettings();
        page.Build(_settingsFile, _state.Today is { } t ? t.Bedtime is { } b ? $"Today: bedtime {b.Hours:00}:{b.Minutes:00}." : "Today: no bedtime." : "");
        page.BedtimeChosen += bedtime =>
        {
            SaveSettings(_settings with { Bedtime = bedtime });
            UseRules();
        };
        page.QuietChosen += (from, until) => SaveSettings(_settings with { QuietFrom = from, QuietUntil = until });
        return page;
    }

    /// <summary>"Try it": a reminder goes off now as one would, in the cabinet and wherever else it is set to go; what came of it.</summary>
    private async Task<(string Said, bool Fine)> TryReminder()
    {
        const string text = "This is how a reminder reaches you.";
        _reminders.Try(text, DateTimeOffset.Now, chime: _settings.ReminderSound);      // in the cabinet; sent on from here, to say how it went
        var now = DateTimeOffset.Now;
        var notice = Reminders.NoticeFor([new Plan(0, text, now, false, TimeSpan.Zero, null, now, null)], now);
        var said = new List<string> { "On the ticket and in the speech bubble" };
        var fine = true;
        if (_settings.ReminderWindows)
        {
            var shown = WindowsNotice.Show(notice.Title, notice.Text);
            said.Add(shown ? "a Windows notification" : "not in Windows (it refused)");
            fine &= shown;
        }
        var where = _settings.ReminderElsewhere;
        var secrets = ElsewhereSecrets.FromJson(_elsewhereKeys.Load());
        foreach (var (name, error) in where.Any ? await Couriers.Send(Couriered, where, secrets, notice) : [])
        {
            said.Add(error is null ? name : $"not {name} ({error})");
            fine &= error is null;
        }
        if (new[] { where.Ntfy, where.Discord, where.Telegram, where.Webhook }.Count(on => on) > Couriers.Parcels(where, secrets, notice).Count())
        {
            said.Add("not everywhere ticked on Your phone (fill in what each asks for)");
            fine = false;
        }
        return (string.Join(", ", said) + ".", fine);
    }

    private Control YourPhonePage()
    {
        var page = new PhoneSettings();
        page.Build(_settings.ReminderElsewhere, ElsewhereSecrets.FromJson(_elsewhereKeys.Load()), _settings.AwayMinutes, _settings.AlsoAtThePc, _settings.Reach,
                   _texting, _stool.HerName());
        page.Chosen += (where, secrets) =>
        {
            // the Telegram bot is the pairing's: kept as it is now, whatever the page held when it was made
            var paired = ElsewhereSecrets.FromJson(_elsewhereKeys.Load());
            SaveSettings(_settings with { ReminderElsewhere = where with { Telegram = _settings.ReminderElsewhere.Telegram } });
            secrets = secrets with { TelegramToken = paired.TelegramToken, TelegramChat = paired.TelegramChat };
            _elsewhereKeys.Save(secrets == new ElsewhereSecrets() ? null : secrets.ToJson());
        };
        page.TelegramForgotten += () =>
        {
            var kept = ElsewhereSecrets.FromJson(_elsewhereKeys.Load()) with { TelegramToken = null, TelegramChat = null };
            _elsewhereKeys.Save(kept == new ElsewhereSecrets() ? null : kept.ToJson());
            SaveSettings(_settings with { ReminderElsewhere = _settings.ReminderElsewhere with { Telegram = false } });
            _texting.Use(null, null);
            _settingsWindow?.RefreshPage("phone");
        };
        page.AwayChosen += minutes => SaveSettings(_settings with { AwayMinutes = minutes });
        page.AtThePcChosen += on => SaveSettings(_settings with { AlsoAtThePc = on });
        page.ReachChosen += reach => SaveSettings(_settings with { Reach = reach });
        return page;
    }

    private Control CalendarsPage()
    {
        var page = new CalendarSettings();
        page.Build(_calendars);
        return page;
    }

    private Control BalancePage()
    {
        var page = new BalanceSettings();
        var today = _state.Today is { } t ? $"Today: {t.EarnedMs / 60_000} of {t.CapMs / 60_000} minutes earned." : "";
        page.Build(_settings, today, [.. OpenWindows.RunningPrograms().Select(file => new PlayProgram(file, OpenWindows.ProgramName(file)))], _tasks);
        page.Programs += programs =>
        {
            SaveSettings(_settings with { PlayPrograms = programs });
            GD.Print($"Main: programs that count as play: {string.Join(", ", programs.Select(p => p.Name).DefaultIfEmpty("none"))}");
        };
        page.PickFile += () => _stool.Pick("A program that counts as play", FileDialog.FileModeEnum.OpenFile, ["*.exe ; Programs"], files =>
        {
            var file = Path.GetFullPath(files[0]);          // the dialog's forward slashes, as Windows names the program in front
            if (IsInstanceValid(page))
                page.Add(new PlayProgram(file, OpenWindows.ProgramName(file)));
        });
        page.Chosen += (weekday, friday, weekend) =>
        {
            SaveSettings(_settings with { WeekdayCapMinutes = weekday, FridayCapMinutes = friday, WeekendCapMinutes = weekend });
            UseRules();
        };
        page.Earning += (focus, activities, leetCode) => SaveSettings(_settings with { FocusEarns = focus, ActivitiesEarn = activities, LeetCodeEarns = leetCode });
        page.Named += NamePlayer;
        return page;
    }

    /// <summary>
    /// The LeetCode name, as LeetCode knows it: with LeetCode on, the screen greets the player and the cabinet reads their
    /// solves; null drops it. A name never turns LeetCode on by itself.
    /// </summary>
    private void NamePlayer(string? username)
    {
        SaveSettings(_settings with { Username = username });
        GD.Print($"Main: the LeetCode name is {username ?? "none"}");
        if (!_settings.Earning.LeetCode)
            return;                                         // no name, or LeetCode off: it earns nothing, and nothing names it
        _cabinet.Screen.Flash($"HI {_settings.Initials}", $"PLAYER {username}".ToUpperInvariant(), 3.0);
        _cabinet.Lights.Burst(LightMode.Celebrate, 2.0);
        _audio.Play("hello");
        _backoffSeconds = 60;
        Poll();
    }

    private Control CabinetPage()
    {
        var page = new CabinetSettings();
        page.Build(_settingsFile, Startup.IsEnabled());
        page.Sized += size => { SaveSettings(_settings with { Size = size }); ApplySize(); };
        page.OnTop += on => { SaveSettings(_settings with { AlwaysOnTop = on }); _window.SetTopmost(on); };
        page.WithWindows += Startup.Set;
        page.Muted += SetMuted;
        page.Tickets += on => SaveSettings(_settings with { InGameTickets = on });
        page.SaveEnergy += on => { SaveSettings(_settings with { EnergySaver = on }); SetPace(); };
        page.Named += _stool.CallMe;
        page.LanguageChosen += _stool.SetLanguage;
        page.Replay += () => PlayIntro(replay: true);
        return page;
    }

    /// <summary>Mute sounds (the tray's switch, or Settings → General): the cabinet's sounds and her voice.</summary>
    private void SetMuted(bool muted)
    {
        SaveSettings(_settings with { Muted = muted });
        _audio.Muted = muted;
        _stool.Muted = muted;
    }

    /// <summary>The rules the player set (caps, bedtime, focus's rate); a new day takes them up, today keeps the ones it began with.</summary>
    private static Rules RulesOf(AppSettings s) => new()
    {
        WeekdayCapMs = s.WeekdayCapMinutes * 60_000L,
        FridayCapMs = s.FridayCapMinutes * 60_000L,
        WeekendCapMs = s.WeekendCapMinutes * 60_000L,
        Bedtime = TimeOnly.TryParseExact(s.Bedtime, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var bedtime)
            ? bedtime.ToTimeSpan() : null,
        FocusPerPlay = Math.Max(1, s.FocusPerPlay),
        Earns = s.Earning,
    };

    private void UseRules()
    {
        _rules = RulesOf(_settings);
        _ledger = new Ledger(_devWarp ? _rules with { MaxTick = TimeSpan.FromMinutes(10) } : _rules);
    }

    /// <summary>
    /// What earns play time, as the cabinet starts or as it changes (the first run, Play time, a LeetCode name given or
    /// dropped): it counts at once, and what a source that's off would bring up goes (the DONE app, her tools for
    /// activities, the tray's LeetCode check).
    /// </summary>
    private void UseEarning()
    {
        var was = _rules.Earns;
        UseRules();
        var earns = _rules.Earns;
        GD.Print($"Main: play time is earned by {string.Join(", ", new[] { (earns.Focus, "focus"), (earns.Activities, "activities"), (earns.LeetCode, "LeetCode") }.Where(s => s.Item1).Select(s => s.Item2).DefaultIfEmpty("nothing"))}");
        _crt.Away("done", !earns.Activities);
        _tray.ShowCheck(earns.LeetCode);
        // no play time: the coins, an IOU ticket in the slot and a game's receipt go out of sight, kept until play time is back
        _cabinet.Tray.Visible = _cabinet.Printer.Visible = _cabinet.Receipt.Visible = earns.Any;
        if (earns.Any && !was.Any)
        {
            // back as the state has it: LeetCode's last answer may have paid meanwhile, unseen
            _cabinet.Tray.Set(_state.Credits);
            if (_state.DebtMs == 0)
                _cabinet.Printer.SetPartial(0);
        }
        if (earns.Any != was.Any || !earns.Any)
            GD.Print(earns.Any ? "Main: play time is back, the balance as it was"
                               : $"Main: no play time, the balance kept out of sight ({_state.Credits} credits, {_state.DebtMs / 60_000} min owed)");
        if (!earns.LeetCode && was.LeetCode && _state.Username is { } known)
            LastPoll(known, DateTimeOffset.Now);
        else if (!earns.LeetCode)
            _state = _state with { Username = null };      // starting with LeetCode off: on again later, the solves made meanwhile are seen without pay
        else if (!was.LeetCode)
        {
            _leetCodeOn++;
            _backoffSeconds = 60;
            _nextPoll = DateTimeOffset.MinValue;            // asked at the next check
        }
    }

    private void AddTimer(double seconds, Action action)
    {
        var timer = new Godot.Timer { WaitTime = seconds, Autostart = true };
        timer.Timeout += action;
        AddChild(timer);
    }
}

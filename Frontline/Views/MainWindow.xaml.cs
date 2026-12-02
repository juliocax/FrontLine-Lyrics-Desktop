using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Linq;
using System.Collections.ObjectModel;
using System.Windows.Data;
using System.Windows.Input;
using System.ComponentModel;
using Windows.ApplicationModel;
using Windows.Services.Store;

namespace FrontLineOverlay
{
    public partial class MainWindow : Window
    {
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int SetWindowLong32(IntPtr hwnd, int index, int newStyle);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr newStyle);
        [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Win32Point pt);
        [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

        private ImageSource? _icoLock;
        private ImageSource? _icoLockOpen;

        private bool isLocked = false;
        private const int LOCK_HOTKEY_ID = 9000;
        private uint lockHotkeyModifiers = 0;
        private uint lockHotKeyVk = 0;
        private bool isCapturingHotkey = false;
        private HwndSource? _hwndSource;
        private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3) };
        private static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : new IntPtr(GetWindowLong32(hwnd, index));

        private static void SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newStyle)
        {
            if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, index, newStyle);
            else SetWindowLong32(hwnd, index, newStyle.ToInt32());
        }

        private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
        private const byte VK_MEDIA_PREV_TRACK = 0xB1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const int MaxWsMessageBytes = 512_000;
        private const int CoverDecodeWidth = 260;
        private const int SkipIconDecodeWidth = 64;
        private const int MaxPythonRestarts = 5;

        private const string HelpWebsiteUrl = "https://juliocax.github.io/FrontLine-Lyrics-Desktop/documentation_v1.8.0.html";
        private const string FeedbackFormUrl = "https://forms.gle/bwV1xeKncmGPATDaA";
        private const string StoreProductUrl = "ms-windows-store://pdp/?ProductId=9P6LNJCL8ZCC";
        private const string StoreReviewUrl = "ms-windows-store://review/?ProductId=9P6LNJCL8ZCC";

        [StructLayout(LayoutKind.Sequential)] public struct Win32Point { public int X; public int Y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        private static Mutex? _appMutex;

        private readonly Random _spinnerRandom = new Random();
        private bool _spinnerAnimating = false;

        private bool isGhostMode = false;
        private bool isResizing = false;
        private bool isManualSyncMode = false;
        private string serverPort = "8765";
        private string currentAppStatus = "IDLE";
        private string currentCoverUrl = "";
        private ClientWebSocket? _webSocket;
        private bool _listenReady;
        private string _lyricsServiceStatus = "ok";
        private DateTime _lyricsWaitStartUtc = DateTime.MinValue;
        private string _lyricsWaitTrackKey = "";
        private bool _lyricsWaitActive;

        private double bgOpacity = 1.0;
        private bool _showThemeBehindLyrics = true;
        private bool _playerClock;
        private bool _manualClockAvailable;
        private bool _manualClockOverride;
        private bool _syncingLangPicker;
        private bool keepOriginalWithTranslation = false;
        private string lastCurrentLyricsOriginal = "";
        private string lastCurrentLyricsRomanized = "";
        private bool lastIsTranslatedActive = false;

        private LockButtonWindow? _lockWin;

        private void ShowLockWin(bool show)
        {
            if (!show || WindowState == WindowState.Minimized)
            {
                if (_lockWin != null && _lockWin.IsVisible) _lockWin.Hide();
                return;
            }

            if (_lockWin == null)
            {
                _lockWin = new LockButtonWindow { Owner = this };
                _lockWin.Clicked += () => ToggleLock(false);
                _lockWin.SetTip(uiStrings[currentAppLanguage]["TipUnlock"]);
                ApplySkipGlyph(_lockWin.Icon, _icoLock);
            }

            _lockWin.Left = Left + 6;
            _lockWin.Top = Top + 6;
            if (!_lockWin.IsVisible) _lockWin.Show();
        }

        private readonly DispatcherTimer _mouseTracker = new() { Interval = TimeSpan.FromMilliseconds(50) };
        private readonly DispatcherTimer _ghostTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
        private readonly DispatcherTimer _opacityPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };

        private Process? pythonServerProcess;
        private readonly CancellationTokenSource _shutdown = new();
        private bool _shuttingDown;
        private int _pythonRestartCount;
        private string? _lastFullLyricsJson;
        private List<LyricLine>? _visibleLyrics;
        private int _currentLyricIndex = -1;
        private int _lyricLineCount = 3;
        private readonly List<TextBlock> _readingLines = new();
        private int _readingHighlighted = -1;
        private int _readingLastScrolled = -1;
        private bool _readingFollowing = true;
        private DateTime _readingManualUntil = DateTime.MinValue;

        private string _lyricAlignment = "center";

        private static readonly (string Code, string Label)[] TranslationTargets =
        {
            ("en", "English"),
            ("pt", "Português (Brasil)"),
            ("es", "Español"),
            ("fr", "Français"),
            ("de", "Deutsch"),
            ("it", "Italiano"),
            ("nl", "Nederlands"),
            ("id", "Bahasa Indonesia"),
            ("ja", "日本語"),
            ("ko", "한국어"),
            ("zh-cn", "简体中文"),
            ("zh-tw", "繁體中文"),
            ("th", "ไทย"),
            ("ar", "العربية"),
            ("he", "עברית"),
            ("el", "Ελληνικά"),
            ("hi", "हिन्दी"),
            ("bn", "বাংলা"),
            ("fa", "فارسی"),
            ("ru", "Русский"),
            ("uk", "Українська"),
            ("pl", "Polski"),
            ("tr", "Türkçe"),
            ("vi", "Tiếng Việt"),
            ("sv", "Svenska"),
            ("fi", "Suomi"),
            ("ro", "Română"),
            ("da", "Dansk"),
            ("cs", "Čeština"),
            ("hu", "Magyar"),
        };
        private string? _syncedTranslationTarget;
        private string _settingsPreferredTranslation => _settingsTranslationEnabled ? _settingsTranslationTarget : _settingsBaseLyricsMode;
        private string _settingsBaseLyricsMode = "original";
        private string _settingsTranslationTarget = "en";
        private bool _settingsTranslationEnabled;
        private bool _syncingTranslationTarget;
        private string _settingsCurrentTranslation = "original";
        private string _settingsTranslationKey = "";
        private string? _settingsPendingTranslation;
        private bool _settingsTranslationFailed;
        private DateTime _settingsTranslationRequestedUtc;

        private string? _autoHoldKey;
        private DateTime _autoHoldUntilUtc = DateTime.MinValue;

        // Persistence (source / Auto / position): idea by Warith Adetayo,
        // stored in ApplicationData.LocalSettings (MSIX) or local JSON.

        private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
        private bool _loadingSettings;
        private DispatcherFrame? _darkDialogFrame;
        private bool _darkDialogResult;
        private bool _wantAuto;
        private bool _autoSyncedWithServer;
        private readonly ObservableCollection<SearchHistoryEntry> _searchHistory = [];
        private ICollectionView? _historyView;
        private string _historySort = "Date";
        private ListSortDirection _historyDir = ListSortDirection.Descending;

        private string currentAppLanguage = "en";
        private string _settingsTab = "lyrics";
        private bool _welcomeWasShownAtLaunch;
        private bool _settingsPreview;
        private readonly Dictionary<string, Dictionary<string, string>> uiStrings = new()
        {
            { "en", new() {
                { "Listen", "LISTEN" }, { "ListenStarting", "STARTING" }, { "ListenStartingTip", "Starting audio service…" }, { "Search", "SEARCH" }, { "ManualSearch", "MANUAL SEARCH" },
                { "Artist", "Artist:" }, { "Song", "Song:" }, { "Find", "FIND" }, { "Cancel", "CANCEL" },
                { "Settings", "SETTINGS" }, { "SettingsTabLyrics", "Lyrics" }, { "SettingsTabTranslate", "Translate" }, { "SettingsTabApp", "General" }, { "ManualSync", "MANUAL SYNC" }, { "Translate", "TRANSLATE LYRICS" },
                { "UILang", "APP LANGUAGE" },
                { "Listening", "Listening..." }, { "Searching", "Searching lyrics..." },
                { "SideListen", "LISTEN" }, { "SideClear", "CLEAR" }, { "Auto", "AUTO" },
                { "KeepOriginal", "Show lyrics below the translation" }, { "PreviewLabel", "PREVIEW" },
                { "MockPrevious", "♪ this is a preview line ♪" }, { "MockCurrent", "This is how your lyrics will look" },
                { "MockNext", "♪ next line preview ♪" }, { "MockCurrentOriginal", "(original) this is a preview line" },
                { "DonateTip", "Leave an optional tip" }, { "ReleaseNotesButton", "VIEW RELEASE NOTES" }, { "ReleaseNotesHeading", "WHAT'S NEW" }, { "ReleaseNotesTooltip", "See what's new in this version" },
                { "FeedbackLink", "Share your feedback" },
                { "StoreUpdate", "New version available" }, { "StoreUpdateCompact", "Update" }, { "StoreUpdateOpenError", "Could not open the Microsoft Store." },
                { "SupportPrompt", "Enjoying the app?" }, { "SupportDonate", "Support" }, { "SupportRate", "Rate" }, { "SupportFeedback", "Feedback" },
                { "TipSupportDonate", "Leave an optional tip to support development." }, { "TipSupportRate", "Rate FrontLine Lyrics on the Store." }, { "TipSupportFeedback", "Report problems or suggest improvements." },
                { "PrevTrack", "Previous track" }, { "NextTrack", "Next track" },
                { "SearchHistory", "SEARCH HISTORY" }, { "HistoryArtist", "Artist" },
                { "HistorySong", "Song" }, { "HistoryDate", "Date" },
                { "HistoryEmpty", "No searches yet." }, { "HistoryRemove", "Remove" },
                { "FontSizeTitle", "FONT SIZE" },
                { "BgOpacityTitle", "BACKGROUND OPACITY" },
                { "Festival", "FESTIVAL" }, { "FestivalMode", "FESTIVAL MODE" },
                { "FestivalIntro", "At live shows, Shazam often fails. Load a setlist, preload lyrics, then tap the first line when the singer starts." },
                { "FestivalApiKey", "setlist.fm API key" },
                { "FestivalApiKeyHint", "Paste your key to search public setlists by artist, and optionally country, venue, or year." },
                { "FestivalApiKeySaved", "Key saved. Paste a new one to replace it." },
                { "FestivalApiLink", "Get a free API key" },
                { "FestivalSaveKey", "SAVE KEY" }, { "FestivalClose", "CLOSE" },
                { "FestivalPlaylists", "SAVED SETLISTS" },
                { "FestivalNewArtist", "Artist or band" }, { "FestivalCreate", "CREATE" },
                { "FestivalEmpty", "No setlists yet. Enter an artist to create one." },
                { "FestivalFetching", "Searching setlists…" },
                { "FestivalNoSetlist", "No setlist found. Starting empty — add songs below." },
                { "FestivalEditorTitle", "SETLIST" }, { "FestivalBack", "BACK" },
                { "FestivalSongsEmpty", "Empty setlist. Add songs below or search during the show." },
                { "FestivalDragHint", "Drag a song to change the order" },
                { "FestivalAdd", "ADD" }, { "FestivalStart", "START" }, { "FestivalDone", "DONE" },
                { "FestivalEdit", "EDIT SETLIST" }, { "FestivalStop", "STOP FESTIVAL" },
                { "FestivalPrevLine", "Previous lyric line" }, { "FestivalNextLine", "Next lyric line" },
                { "FestivalSongOne", "1 song" }, { "FestivalSongMany", "{0} songs" },
                { "FestivalDeleteConfirm", "Delete this setlist?" },
                { "ConfirmAction", "Delete" }, { "ConfirmCancel", "Cancel" }, { "ConfirmOk", "OK" },
                { "FestivalSearchArtist", "Search artist or band" },
                { "FestivalPlaylistName", "Playlist name" },
                { "FestivalSearch", "SEARCH" },
                { "FestivalEmptySearch", "Search by artist or band. Country, venue, and year are optional." },
                { "FestivalSearchResults", "RECENT SETLISTS" },
                { "FestivalSearchCountry", "Country (optional)" },
                { "FestivalSearchVenue", "Venue (optional)" },
                { "FestivalSearchYear", "Year (optional)" },
                { "FestivalNoResults", "No setlists matched. Spell the artist or band the way it appears on setlist.fm. Country can be a 2-letter code (BR, US) or the full name. Venue and year are optional — if this is too narrow, search with the artist only." },
                { "FestivalCreateFromResult", "CREATE PLAYLIST" },
                { "FestivalApiKeyBad", "API key rejected. Check it at setlist.fm." },
                { "FestivalPrevSong", "Previous song in the setlist" },
                { "FestivalNextSong", "Next song in the setlist" },
                { "FestivalNoLyrics", "No lyrics for this song yet." },
                { "FestivalNextUp", "NEXT UP" },
                { "FestivalContinue", "CONTINUE" },
                { "FestivalSetlistEnd", "End of the setlist." },
                { "TipFestivalContinue", "Start the next song in the setlist" },
                { "TipListen", "Identify what's playing and show synced lyrics" },
                { "TipSearch", "Search for a song by artist and title" },
                { "TipFestival", "Open Festival Mode for live shows" },
                { "TipHelp", "Open the Frontline website" },
                { "TipBack", "Go back" },
                { "TipSettings", "Settings" },
                { "TipMinimize", "Minimize" },
                { "TipRestore", "Restore window" },
                { "TipClose", "Close Frontline" },
                { "TipAuto", "Follow the player automatically" },
                { "TipClear", "Clear the current lyrics" },
                { "TipFind", "Search lyrics for this artist and song" },
                { "TipFestivalSearch", "Search public setlists by artist, with optional country, venue, and year" },
                { "TipFestivalCreate", "Create an empty playlist with this name" },
                { "TipFestivalCreateFromResult", "Create a playlist from the selected setlist" },
                { "TipFestivalSaveKey", "Save your setlist.fm API key on this device" },
                { "TipFestivalStart", "Start this setlist in Festival Mode" },
                { "TipFestivalDone", "Return to the lyrics" },
                { "TipFestivalAdd", "Add this song to the setlist" },
                { "TipFestivalEdit", "Edit the current festival setlist" },
                { "TipFestivalStop", "Stop Festival Mode and save the setlist" },
                { "TipManualSync", "Tap a lyric line to set the timing" },
                { "LockShortcutTitle", "LOCK SHORTCUT" },
                { "LockShortcutHint", "(appears in the left corner on mouse hover)" },
                { "LockFirstTime", "The overlay is locked." },
                { "LockToastMsg", "Locked. Click the padlock to unlock." },
                { "HotkeyFailed", "This combination is already in use by Windows or another app. Try another one." },
                { "LockNone", "None (click to set)" },
                { "LockCapturing", "Press... (Esc cancels, Del clears)" },
                { "TipLock", "Lock overlay: clicks pass through to the app behind it" },
                { "TipUnlock", "Unlock overlay: move and click it again" },
            }},
            { "pt", new() {
                { "Listen", "OUVIR" }, { "ListenStarting", "INICIANDO" }, { "ListenStartingTip", "Iniciando serviço de áudio…" }, { "Search", "BUSCAR" }, { "ManualSearch", "BUSCA MANUAL" },
                { "Artist", "Artista:" }, { "Song", "Música:" }, { "Find", "BUSCAR" }, { "Cancel", "CANCELAR" },
                { "Settings", "CONFIGURAÇÕES" }, { "SettingsTabLyrics", "Letra" }, { "SettingsTabTranslate", "Traduzir" }, { "SettingsTabApp", "Geral" }, { "ManualSync", "SINC. MANUAL" }, { "Translate", "TRADUZIR LETRAS" },
                { "UILang", "IDIOMA DO APP" },
                { "Listening", "Ouvindo..." }, { "Searching", "Buscando letra..." },
                { "SideListen", "OUVIR" }, { "SideClear", "LIMPAR" }, { "Auto", "AUTO" },
                { "KeepOriginal", "Mostrar letra abaixo da tradução" }, { "PreviewLabel", "PRÉVIA" },
                { "MockPrevious", "♪ esta é uma linha de exemplo ♪" }, { "MockCurrent", "É assim que sua letra vai aparecer" },
                { "MockNext", "♪ próxima linha de exemplo ♪" }, { "MockCurrentOriginal", "(original) esta é uma linha de exemplo" },
                { "DonateTip", "Deixe uma gorjeta opcional" }, { "ReleaseNotesButton", "VER NOVIDADES DA VERSÃO" }, { "ReleaseNotesHeading", "NOVIDADES" }, { "ReleaseNotesTooltip", "Veja as novidades desta versão" },
                { "FeedbackLink", "Deixe seu feedback" },
                { "StoreUpdate", "Nova versão disponível" }, { "StoreUpdateCompact", "Atualizar" }, { "StoreUpdateOpenError", "Não foi possível abrir a Microsoft Store." },
                { "SupportPrompt", "Gostando do app?" }, { "SupportDonate", "Apoie" }, { "SupportRate", "Avalie" }, { "SupportFeedback", "Feedback" },
                { "TipSupportDonate", "Deixe uma gorjeta opcional para apoiar o desenvolvimento." }, { "TipSupportRate", "Avalie o Frontline Lyrics na loja." }, { "TipSupportFeedback", "Relate problemas ou sugira melhorias." },
                { "PrevTrack", "Faixa anterior" }, { "NextTrack", "Próxima faixa" },
                { "SearchHistory", "HISTÓRICO DE BUSCA" }, { "HistoryArtist", "Artista" },
                { "HistorySong", "Música" }, { "HistoryDate", "Data" },
                { "HistoryEmpty", "Nenhuma busca ainda." }, { "HistoryRemove", "Remover" },
                { "FontSizeTitle", "TAMANHO DA FONTE" },
                { "BgOpacityTitle", "OPACIDADE DO FUNDO" },
                { "Festival", "FESTIVAL" }, { "FestivalMode", "MODO FESTIVAL" },
                { "FestivalIntro", "Em shows, o Shazam costuma falhar. Carregue o setlist, pré-carregue as letras e toque a primeira linha quando o cantor começar." },
                { "FestivalApiKey", "Chave da API setlist.fm" },
                { "FestivalApiKeyHint", "Cole a chave para buscar setlists públicos por artista e, se quiser, país, local ou ano." },
                { "FestivalApiKeySaved", "Chave salva. Cole outra para substituir." },
                { "FestivalApiLink", "Obter uma chave grátis" },
                { "FestivalSaveKey", "SALVAR CHAVE" }, { "FestivalClose", "FECHAR" },
                { "FestivalPlaylists", "SETLISTS SALVOS" },
                { "FestivalNewArtist", "Artista ou banda" }, { "FestivalCreate", "CRIAR" },
                { "FestivalEmpty", "Nenhum setlist ainda. Digite um artista para criar." },
                { "FestivalFetching", "Buscando setlists…" },
                { "FestivalNoSetlist", "Nenhum setlist encontrado. Lista vazia — adicione músicas abaixo." },
                { "FestivalEditorTitle", "SETLIST" }, { "FestivalBack", "VOLTAR" },
                { "FestivalSongsEmpty", "Setlist vazio. Adicione músicas abaixo ou busque durante o show." },
                { "FestivalDragHint", "Arraste uma faixa para mudar a ordem" },
                { "FestivalAdd", "ADICIONAR" }, { "FestivalStart", "COMEÇAR" }, { "FestivalDone", "PRONTO" },
                { "FestivalEdit", "EDITAR SETLIST" }, { "FestivalStop", "PARAR FESTIVAL" },
                { "FestivalPrevLine", "Linha anterior" }, { "FestivalNextLine", "Próxima linha" },
                { "FestivalSongOne", "1 música" }, { "FestivalSongMany", "{0} músicas" },
                { "FestivalDeleteConfirm", "Excluir este setlist?" },
                { "ConfirmAction", "Excluir" }, { "ConfirmCancel", "Cancelar" }, { "ConfirmOk", "OK" },
                { "FestivalSearchArtist", "Buscar artista ou banda" },
                { "FestivalPlaylistName", "Nome da playlist" },
                { "FestivalSearch", "BUSCAR" },
                { "FestivalEmptySearch", "Busque por artista ou banda. País, local e ano são opcionais." },
                { "FestivalSearchResults", "SETLISTS RECENTES" },
                { "FestivalSearchCountry", "País (opcional)" },
                { "FestivalSearchVenue", "Local (opcional)" },
                { "FestivalSearchYear", "Ano (opcional)" },
                { "FestivalNoResults", "Nenhum setlist encontrado. Escreva o nome do artista ou da banda como aparece no setlist.fm. O país pode ser o código de 2 letras (BR, US) ou o nome completo. Local e ano são opcionais — se a busca ficou estreita demais, tente só o artista." },
                { "FestivalCreateFromResult", "CRIAR PLAYLIST" },
                { "FestivalApiKeyBad", "Chave da API recusada. Confira no setlist.fm." },
                { "FestivalPrevSong", "Música anterior do setlist" },
                { "FestivalNextSong", "Próxima música do setlist" },
                { "FestivalNoLyrics", "Ainda não há letra desta música." },
                { "FestivalNextUp", "A SEGUIR" },
                { "FestivalContinue", "CONTINUAR" },
                { "FestivalSetlistEnd", "Fim do setlist." },
                { "TipFestivalContinue", "Ir para a próxima música do setlist" },
                { "TipListen", "Identificar o que está tocando e mostrar a letra sincronizada" },
                { "TipSearch", "Buscar uma música por artista e título" },
                { "TipFestival", "Abrir o Modo Festival para shows ao vivo" },
                { "TipHelp", "Abrir o site do Frontline" },
                { "TipBack", "Voltar" },
                { "TipSettings", "Configurações" },
                { "TipMinimize", "Minimizar" },
                { "TipRestore", "Restaurar janela" },
                { "TipClose", "Fechar o Frontline" },
                { "TipAuto", "Acompanhar o player automaticamente" },
                { "TipClear", "Limpar a letra atual" },
                { "TipFind", "Buscar a letra deste artista e música" },
                { "TipFestivalSearch", "Buscar setlists públicos por artista, com país, local e ano opcionais" },
                { "TipFestivalCreate", "Criar uma playlist vazia com este nome" },
                { "TipFestivalCreateFromResult", "Criar uma playlist a partir do setlist selecionado" },
                { "TipFestivalSaveKey", "Salvar a chave da API setlist.fm neste aparelho" },
                { "TipFestivalStart", "Começar este setlist no Modo Festival" },
                { "TipFestivalDone", "Voltar para a letra" },
                { "TipFestivalAdd", "Adicionar esta música ao setlist" },
                { "TipFestivalEdit", "Editar o setlist do festival" },
                { "TipFestivalStop", "Parar o Modo Festival e salvar o setlist" },
                { "TipManualSync", "Toque numa linha da letra para ajustar o tempo" },
                { "LockShortcutTitle", "ATALHO PARA TRAVAR (LOCK)" },
                { "LockShortcutHint", "(aparece no canto esquerdo ao passar o mouse)" },
                { "LockFirstTime", "A sobreposição está travada." },
                { "LockToastMsg", "Travado. Clique no cadeado para destravar." },
                { "HotkeyFailed", "Essa combinação já está em uso pelo Windows ou outro app. Tente outra." },
                { "LockNone", "Nenhum (clique p/ definir)" },
                { "LockCapturing", "Pressione... (Esc cancela, Del limpa)" },
                { "TipLock", "Travar sobreposição: os cliques passam para o app de trás" },
                { "TipUnlock", "Destravar sobreposição: voltar a mover e clicar nela" },
            }},
            { "es", new() {
                { "Listen", "ESCUCHAR" }, { "ListenStarting", "INICIANDO" }, { "ListenStartingTip", "Iniciando el servicio de audio…" }, { "Search", "BUSCAR" }, { "ManualSearch", "BÚSQUEDA MANUAL" },
                { "Artist", "Artista:" }, { "Song", "Canción:" }, { "Find", "BUSCAR" }, { "Cancel", "CANCELAR" },
                { "Settings", "AJUSTES" }, { "SettingsTabLyrics", "Letra" }, { "SettingsTabTranslate", "Traducir" }, { "SettingsTabApp", "General" }, { "ManualSync", "SINC. MANUAL" }, { "Translate", "TRADUCIR LETRAS" },
                { "UILang", "IDIOMA DE LA APP" },
                { "Listening", "Escuchando..." }, { "Searching", "Buscando letra..." },
                { "SideListen", "ESCUCHAR" }, { "SideClear", "LIMPIAR" }, { "Auto", "AUTO" },
                { "KeepOriginal", "Mostrar letra debajo de la traducción" }, { "PreviewLabel", "VISTA PREVIA" },
                { "MockPrevious", "♪ esta es una línea de ejemplo ♪" }, { "MockCurrent", "Así se verá tu letra" },
                { "MockNext", "♪ próxima línea de ejemplo ♪" }, { "MockCurrentOriginal", "(original) esta es una línea de ejemplo" },
                { "DonateTip", "Deja una propina opcional" }, { "ReleaseNotesButton", "VER NOTAS DE LA VERSIÓN" }, { "ReleaseNotesHeading", "NOVEDADES" }, { "ReleaseNotesTooltip", "Ver las novedades de esta versión" },
                { "FeedbackLink", "Deja tus comentarios" },
                { "StoreUpdate", "Nueva versión disponible" }, { "StoreUpdateCompact", "Actualizar" }, { "StoreUpdateOpenError", "No se pudo abrir Microsoft Store." },
                { "SupportPrompt", "¿Te gusta la app?" }, { "SupportDonate", "Apoya" }, { "SupportRate", "Valora" }, { "SupportFeedback", "Feedback" },
                { "TipSupportDonate", "Deja una propina opcional para apoyar el desarrollo." }, { "TipSupportRate", "Valora FrontLine Lyrics en la tienda." }, { "TipSupportFeedback", "Informa de problemas o sugiere mejoras." },
                { "PrevTrack", "Pista anterior" }, { "NextTrack", "Pista siguiente" },
                { "SearchHistory", "HISTORIAL DE BÚSQUEDA" }, { "HistoryArtist", "Artista" },
                { "HistorySong", "Canción" }, { "HistoryDate", "Fecha" },
                { "HistoryEmpty", "Aún no hay búsquedas." },                 { "HistoryRemove", "Quitar" },
                { "FontSizeTitle", "TAMAÑO DE FUENTE" },
                { "BgOpacityTitle", "OPACIDAD DE FONDO" },
                { "Festival", "FESTIVAL" }, { "FestivalMode", "MODO FESTIVAL" },
                { "FestivalIntro", "En conciertos, Shazam suele fallar. Carga el setlist, precarga las letras y toca la primera línea cuando empiece el cantante." },
                { "FestivalApiKey", "Clave API de setlist.fm" },
                { "FestivalApiKeyHint", "Pega la clave para buscar setlists públicos por artista y, si quieres, país, recinto o año." },
                { "FestivalApiKeySaved", "Clave guardada. Pega otra para reemplazarla." },
                { "FestivalApiLink", "Obtener una clave gratis" },
                { "FestivalSaveKey", "GUARDAR CLAVE" }, { "FestivalClose", "CERRAR" },
                { "FestivalPlaylists", "SETLISTS GUARDADOS" },
                { "FestivalNewArtist", "Artista o banda" }, { "FestivalCreate", "CREAR" },
                { "FestivalEmpty", "Aún no hay setlists. Escribe un artista para crear uno." },
                { "FestivalFetching", "Buscando setlists…" },
                { "FestivalNoSetlist", "No se encontró setlist. Lista vacía — añade canciones abajo." },
                { "FestivalEditorTitle", "SETLIST" }, { "FestivalBack", "ATRÁS" },
                { "FestivalSongsEmpty", "Setlist vacío. Añade canciones abajo o busca durante el show." },
                { "FestivalDragHint", "Arrastra una canción para cambiar el orden" },
                { "FestivalAdd", "AÑADIR" }, { "FestivalStart", "EMPEZAR" }, { "FestivalDone", "LISTO" },
                { "FestivalEdit", "EDITAR SETLIST" }, { "FestivalStop", "PARAR FESTIVAL" },
                { "FestivalPrevLine", "Línea anterior" }, { "FestivalNextLine", "Siguiente línea" },
                { "FestivalSongOne", "1 canción" }, { "FestivalSongMany", "{0} canciones" },
                { "FestivalDeleteConfirm", "¿Eliminar este setlist?" },
                { "ConfirmAction", "Eliminar" }, { "ConfirmCancel", "Cancelar" }, { "ConfirmOk", "OK" },
                { "FestivalSearchArtist", "Buscar artista o banda" },
                { "FestivalPlaylistName", "Nombre de la playlist" },
                { "FestivalSearch", "BUSCAR" },
                { "FestivalEmptySearch", "Busca por artista o banda. País, recinto y año son opcionales." },
                { "FestivalSearchResults", "SETLISTS RECIENTES" },
                { "FestivalSearchCountry", "País (opcional)" },
                { "FestivalSearchVenue", "Recinto (opcional)" },
                { "FestivalSearchYear", "Año (opcional)" },
                { "FestivalNoResults", "No hay setlists. Escribe el artista o la banda tal como aparece en setlist.fm. El país puede ser el código de 2 letras (BR, US) o el nombre completo. Recinto y año son opcionales — si la búsqueda es demasiado estrecha, prueba solo con el artista." },
                { "FestivalCreateFromResult", "CREAR PLAYLIST" },
                { "FestivalApiKeyBad", "Clave API rechazada. Revísala en setlist.fm." },
                { "FestivalPrevSong", "Canción anterior del setlist" },
                { "FestivalNextSong", "Siguiente canción del setlist" },
                { "FestivalNoLyrics", "Todavía no hay letra de esta canción." },
                { "FestivalNextUp", "A CONTINUACIÓN" },
                { "FestivalContinue", "CONTINUAR" },
                { "FestivalSetlistEnd", "Fin del setlist." },
                { "TipFestivalContinue", "Pasar a la siguiente canción del setlist" },
                { "TipListen", "Identificar lo que suena y mostrar la letra sincronizada" },
                { "TipSearch", "Buscar una canción por artista y título" },
                { "TipFestival", "Abrir el Modo Festival para conciertos" },
                { "TipHelp", "Abrir el sitio de Frontline" },
                { "TipBack", "Volver" },
                { "TipSettings", "Ajustes" },
                { "TipMinimize", "Minimizar" },
                { "TipRestore", "Restaurar ventana" },
                { "TipClose", "Cerrar Frontline" },
                { "TipAuto", "Seguir el reproductor automáticamente" },
                { "TipClear", "Limpiar la letra actual" },
                { "TipFind", "Buscar la letra de este artista y canción" },
                { "TipFestivalSearch", "Buscar setlists públicos por artista, con país, recinto y año opcionales" },
                { "TipFestivalCreate", "Crear una playlist vacía con este nombre" },
                { "TipFestivalCreateFromResult", "Crear una playlist a partir del setlist seleccionado" },
                { "TipFestivalSaveKey", "Guardar la clave API de setlist.fm en este dispositivo" },
                { "TipFestivalStart", "Empezar este setlist en Modo Festival" },
                { "TipFestivalDone", "Volver a la letra" },
                { "TipFestivalAdd", "Añadir esta canción al setlist" },
                { "TipFestivalEdit", "Editar el setlist del festival" },
                { "TipFestivalStop", "Parar el Modo Festival y guardar el setlist" },
                { "TipManualSync", "Toca una línea de la letra para ajustar el tiempo" },
                { "LockShortcutTitle", "ATAJO DE BLOQUEO (LOCK)" },
                { "LockShortcutHint", "(aparece en la esquina izquierda al pasar el ratón)" },
                { "LockFirstTime", "La superposición está bloqueada." },
                { "LockToastMsg", "Bloqueado. Haz clic en el candado para desbloquear." },
                { "HotkeyFailed", "Esta combinación ya está en uso por Windows u otra aplicación. Intenta con otra." },
                { "LockNone", "Ninguno (clic para establecer)" },
                { "LockCapturing", "Presiona... (Esc cancela, Del borra)" },
                { "TipLock", "Bloquear superposición: los clics pasan a la app de atrás" },
                { "TipUnlock", "Desbloquear superposición: volver a moverla y hacer clic" },
            }},
            { "id", new() {
                { "Listen", "DENGAR" }, { "ListenStarting", "MEMULAI" }, { "ListenStartingTip", "Memulai layanan audio…" }, { "Search", "CARI" }, { "ManualSearch", "PENCARIAN MANUAL" },
                { "Artist", "Artis:" }, { "Song", "Lagu:" }, { "Find", "CARI" }, { "Cancel", "BATAL" },
                { "Settings", "PENGATURAN" }, { "SettingsTabLyrics", "Lirik" }, { "SettingsTabTranslate", "Terjemah" }, { "SettingsTabApp", "Umum" }, { "ManualSync", "SINKRON MANUAL" }, { "Translate", "TERJEMAHKAN LIRIK" },
                { "UILang", "BAHASA APLIKASI" },
                { "Listening", "Mendengarkan..." }, { "Searching", "Mencari lirik..." },
                { "SideListen", "DENGAR" }, { "SideClear", "HAPUS" }, { "Auto", "AUTO" },
                { "KeepOriginal", "Tampilkan lirik di bawah terjemahan" }, { "PreviewLabel", "PRATINJAU" },
                { "MockPrevious", "♪ ini baris contoh ♪" }, { "MockCurrent", "Lirik Anda akan tampil seperti ini" },
                { "MockNext", "♪ baris berikutnya ♪" }, { "MockCurrentOriginal", "(asli) ini baris contoh" },
                { "DonateTip", "Tinggalkan tip opsional" }, { "ReleaseNotesButton", "LIHAT CATATAN RILIS" }, { "ReleaseNotesHeading", "YANG BARU" }, { "ReleaseNotesTooltip", "Lihat yang baru di versi ini" },
                { "FeedbackLink", "Berikan tanggapan Anda" },
                { "StoreUpdate", "Versi baru tersedia" }, { "StoreUpdateCompact", "Perbarui" }, { "StoreUpdateOpenError", "Microsoft Store tidak dapat dibuka." },
                { "SupportPrompt", "Suka aplikasinya?" }, { "SupportDonate", "Dukung" }, { "SupportRate", "Nilai" }, { "SupportFeedback", "Masukan" },
                { "TipSupportDonate", "Tinggalkan tip opsional untuk mendukung pengembangan." }, { "TipSupportRate", "Beri nilai FrontLine Lyrics di toko." }, { "TipSupportFeedback", "Laporkan masalah atau sarankan perbaikan." },
                { "PrevTrack", "Lagu sebelumnya" }, { "NextTrack", "Lagu berikutnya" },
                { "SearchHistory", "RIWAYAT PENCARIAN" }, { "HistoryArtist", "Artis" },
                { "HistorySong", "Lagu" }, { "HistoryDate", "Tanggal" },
                { "HistoryEmpty", "Belum ada pencarian." }, { "HistoryRemove", "Hapus" },
                { "FontSizeTitle", "UKURAN FONT" },
                { "BgOpacityTitle", "OPASITAS LATAR" },
                { "Festival", "FESTIVAL" }, { "FestivalMode", "MODE FESTIVAL" },
                { "FestivalIntro", "Di konser, Shazam sering gagal. Muat setlist, siapkan liriknya lebih dulu, lalu ketuk baris pertama saat penyanyi mulai." },
                { "FestivalApiKey", "Kunci API setlist.fm" },
                { "FestivalApiKeyHint", "Tempel kunci untuk mencari setlist publik berdasarkan artis, plus negara, tempat, atau tahun jika perlu." },
                { "FestivalApiKeySaved", "Kunci tersimpan. Tempel yang baru untuk mengganti." },
                { "FestivalApiLink", "Dapatkan kunci gratis" },
                { "FestivalSaveKey", "SIMPAN KUNCI" }, { "FestivalClose", "TUTUP" },
                { "FestivalPlaylists", "SETLIST TERSIMPAN" },
                { "FestivalNewArtist", "Artis atau band" }, { "FestivalCreate", "BUAT" },
                { "FestivalEmpty", "Belum ada setlist. Masukkan nama playlist untuk membuat." },
                { "FestivalFetching", "Mencari setlist…" },
                { "FestivalNoSetlist", "Setlist tidak ditemukan." },
                { "FestivalEditorTitle", "SETLIST" }, { "FestivalBack", "KEMBALI" },
                { "FestivalSongsEmpty", "Setlist kosong. Tambah lagu di bawah atau cari selama acara." },
                { "FestivalDragHint", "Seret lagu untuk mengubah urutan" },
                { "FestivalAdd", "TAMBAH" }, { "FestivalStart", "MULAI" }, { "FestivalDone", "SELESAI" },
                { "FestivalEdit", "EDIT SETLIST" }, { "FestivalStop", "HENTIKAN FESTIVAL" },
                { "FestivalPrevLine", "Baris lirik sebelumnya" }, { "FestivalNextLine", "Baris lirik berikutnya" },
                { "FestivalSongOne", "1 lagu" }, { "FestivalSongMany", "{0} lagu" },
                { "FestivalDeleteConfirm", "Hapus setlist ini?" },
                { "ConfirmAction", "Hapus" }, { "ConfirmCancel", "Batal" }, { "ConfirmOk", "OK" },
                { "FestivalSearchArtist", "Cari artis atau band" },
                { "FestivalPlaylistName", "Nama playlist" },
                { "FestivalSearch", "CARI" },
                { "FestivalEmptySearch", "Cari artis atau band. Negara, tempat, dan tahun bersifat opsional." },
                { "FestivalSearchResults", "SETLIST TERBARU" },
                { "FestivalSearchCountry", "Negara (opsional)" },
                { "FestivalSearchVenue", "Tempat (opsional)" },
                { "FestivalSearchYear", "Tahun (opsional)" },
                { "FestivalNoResults", "Tidak ada setlist. Tulis nama artis atau band persis seperti di setlist.fm. Negara bisa kode 2 huruf (BR, US) atau nama lengkap. Tempat dan tahun opsional — jika terlalu sempit, cari dengan artis saja." },
                { "FestivalCreateFromResult", "BUAT PLAYLIST" },
                { "FestivalApiKeyBad", "Kunci API ditolak. Periksa di setlist.fm." },
                { "FestivalPrevSong", "Lagu sebelumnya di setlist" },
                { "FestivalNextSong", "Lagu berikutnya di setlist" },
                { "FestivalNoLyrics", "Lirik lagu ini belum tersedia." },
                { "FestivalNextUp", "SELANJUTNYA" },
                { "FestivalContinue", "LANJUT" },
                { "FestivalSetlistEnd", "Setlist selesai." },
                { "TipFestivalContinue", "Lanjut ke lagu berikutnya di setlist" },
                { "TipListen", "Kenali lagu yang diputar dan tampilkan lirik tersinkron" },
                { "TipSearch", "Cari lagu berdasarkan artis dan judul" },
                { "TipFestival", "Buka Mode Festival untuk konser langsung" },
                { "TipHelp", "Buka situs Frontline" },
                { "TipBack", "Kembali" },
                { "TipSettings", "Pengaturan" },
                { "TipMinimize", "Minimalkan" },
                { "TipRestore", "Pulihkan jendela" },
                { "TipClose", "Tutup Frontline" },
                { "TipAuto", "Ikuti pemutar secara otomatis" },
                { "TipClear", "Hapus lirik saat ini" },
                { "TipFind", "Cari lirik artis dan lagu ini" },
                { "TipFestivalSearch", "Cari setlist publik berdasarkan artis, dengan negara, tempat, dan tahun opsional" },
                { "TipFestivalCreate", "Buat playlist kosong dengan nama ini" },
                { "TipFestivalCreateFromResult", "Buat playlist dari setlist yang dipilih" },
                { "TipFestivalSaveKey", "Simpan kunci API setlist.fm di perangkat ini" },
                { "TipFestivalStart", "Mulai setlist ini di Mode Festival" },
                { "TipFestivalDone", "Kembali ke lirik" },
                { "TipFestivalAdd", "Tambahkan lagu ini ke setlist" },
                { "TipFestivalEdit", "Edit setlist festival" },
                { "TipFestivalStop", "Hentikan Mode Festival dan simpan setlist" },
                { "TipManualSync", "Ketuk baris lirik untuk mengatur waktu" },
                { "LockShortcutTitle", "PINTASAN KUNCI (LOCK)" },
                { "LockShortcutHint", "(muncul di sudut kiri saat kursor diarahkan)" },
                { "LockFirstTime", "Overlay telah dikunci." },
                { "LockToastMsg", "Terkunci. Klik gembok untuk membuka kunci." },
                { "HotkeyFailed", "Kombinasi ini sudah digunakan oleh Windows atau aplikasi lain. Coba yang lain." },
                { "LockNone", "Tidak ada (klik untuk mengatur)" },
                { "LockCapturing", "Tekan... (Esc batal, Del hapus)" },
                { "TipLock", "Kunci overlay: klik diteruskan ke aplikasi di belakangnya" },
                { "TipUnlock", "Buka kunci overlay: bisa digerakkan dan diklik lagi" },
            }}
        };

        private void SldBgOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            bgOpacity = e.NewValue;
            if (_loadingSettings) return;
            if (IsLoaded) UpdateVisualState(isGhostMode);
            ScheduleSave();
        }

        private void ChkThemeBehindLyrics_Click(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            _showThemeBehindLyrics = ChkThemeBehindLyrics.IsChecked == true;
            ScheduleSave();
            UpdateVisualState(isGhostMode);
        }

        private void UpdateOpacityPreview()
        {
            if (OpacityPreviewOverlay == null) return;

            byte alpha = (byte)(255 * bgOpacity);
            OpacityPreviewOverlay.Background = new SolidColorBrush(Color.FromArgb(alpha, 5, 5, 5));

            var t = uiStrings[currentAppLanguage];

            if (currentAppStatus == "IDLE")
            {
                LblPreviewPrevious.Text = t["MockPrevious"];
                LblPreviewCurrent.Text = t["MockCurrent"];
                LblPreviewNext.Text = t["MockNext"];
                LblPreviewCurrentOriginal.Text = t["MockCurrentOriginal"];
                LblPreviewCurrentOriginal.Visibility = keepOriginalWithTranslation ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                LblPreviewPrevious.Text = LblPrevious.Text;
                LblPreviewCurrent.Text = LblCurrent.Text;
                LblPreviewNext.Text = LblNext.Text;
                LblPreviewCurrentOriginal.Text = LblCurrentOriginal.Text;
                LblPreviewCurrentOriginal.Visibility = LblCurrentOriginal.Visibility;
            }

            SetSettingsPreviewMode(true);
            OpacityPreviewOverlay.Visibility = Visibility.Visible;
            _opacityPreviewTimer.Stop();
            _opacityPreviewTimer.Start();
        }

        private void SettingsPopup_Opened(object? sender, EventArgs e)
        {
            UpdateSettingsPresentation();
            SyncSettingsSegments();
            SyncSettingsTypography();
            ShowSettingsTab(_settingsTab);
            UpdateVisualState(false);
            RepositionSettingsPopup();
            SettingsCloseButton.Focus();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SettingsMonitorInfo
        {
            public int Size;
            public RECT Monitor;
            public RECT Work;
            public uint Flags;
        }

        [DllImport("user32.dll", EntryPoint = "MonitorFromWindow")]
        private static extern IntPtr SettingsMonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SettingsGetMonitorInfo(IntPtr monitor, ref SettingsMonitorInfo info);

        private CustomPopupPlacement[] PlaceSettingsPopup(Size popupSize, Size targetSize, Point offset)
        {
            var info = new SettingsMonitorInfo { Size = Marshal.SizeOf<SettingsMonitorInfo>() };
            IntPtr monitor = SettingsMonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
            if (monitor == IntPtr.Zero || !SettingsGetMonitorInfo(monitor, ref info))
            {
                // A conservative fallback keeps the panel inside the menu's right edge.
                return new[] { new CustomPopupPlacement(
                    new Point(Math.Max(0, targetSize.Width - popupSize.Width), 0), PopupPrimaryAxis.None) };
            }

            Point origin = MainBorder.PointToScreen(new Point(0, 0));
            DpiScale dpi = VisualTreeHelper.GetDpi(MainBorder);
            // WPF invokes this callback with device-space bounds, and consumes the
            // returned displacement in that same screen space. Do not scale sizes twice.
            double desiredX = origin.X + targetSize.Width - 10.0 * dpi.DpiScaleX;
            double desiredY = origin.Y;
            double rightLimit = Math.Max(info.Work.Left, info.Work.Right - popupSize.Width);
            double bottomLimit = Math.Max(info.Work.Top, info.Work.Bottom - popupSize.Height);
            double x = Math.Clamp(desiredX, info.Work.Left, rightLimit);
            double y = Math.Clamp(desiredY, info.Work.Top, bottomLimit);

            // Prefer the existing right-hand attachment. As space runs out, slide
            // left over the menu instead of clipping the panel or flipping sides.
            return new[] { new CustomPopupPlacement(
                new Point(x - origin.X, y - origin.Y), PopupPrimaryAxis.None) };
        }

        private void RepositionSettingsPopup()
        {
            if (SettingsPopup?.IsOpen != true) return;
            // WPF popups do not automatically follow their owner's movement.
            double offset = SettingsPopup.HorizontalOffset;
            SettingsPopup.SetCurrentValue(Popup.HorizontalOffsetProperty, offset + 0.1);
            SettingsPopup.SetCurrentValue(Popup.HorizontalOffsetProperty, offset);
        }

        private void SettingsPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Empty settings surfaces must not bubble into the owner's DragMove.
            // Child controls keep their own input handling; only the main app body drags.
            e.Handled = true;
        }

        private void CloseSettings_Click(object sender, RoutedEventArgs e)
        {
            BtnMenu.IsChecked = false;
        }

        private void SettingsPopup_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Let shortcut capture consume Escape to cancel its own edit first.
            if (e.Key != Key.Escape || isCapturingHotkey) return;
            BtnMenu.IsChecked = false;
            e.Handled = true;
        }

        private void SettingsLineChoice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton button && button.Tag is string tag)
                SelectCombo(CmbLyricLines, tag);
            SyncSettingsSegments();
        }

        private void SettingsAlignmentChoice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton button && button.Tag is string tag)
                SelectCombo(CmbLyricAlignment, tag);
            SyncSettingsSegments();
        }

        private void SettingsLanguageChoice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton button && button.Tag is string language)
                ApplyUILanguage(language);
        }

        private void SyncSettingsSegments()
        {
            if (SettingsLinesSegment == null || SettingsAlignmentSegment == null || SettingsLanguageSegment == null) return;
            foreach (ToggleButton button in SettingsLinesSegment.Children)
            {
                button.IsChecked = button.Tag?.ToString() == _lyricLineCount.ToString();
                button.ToolTip = button.Content;
            }
            SettingsFullLinesChoice.IsChecked = _lyricLineCount == 0;
            foreach (ToggleButton button in SettingsAlignmentSegment.Children)
            {
                string alignment = button.Tag?.ToString() ?? "center";
                button.IsChecked = alignment == _lyricAlignment;
                button.ToolTip = LocalizedAlignment(currentAppLanguage, alignment);
            }
            foreach (ToggleButton button in SettingsLanguageSegment.Children)
                button.IsChecked = button.Tag?.ToString() == currentAppLanguage;
        }

        private void SyncSettingsTypography()
        {
            if (SettingsBold == null || SettingsItalic == null) return;
            SettingsBold.IsChecked = LyricWeights.Resolve(_lyricWeightId).ToOpenTypeWeight() >= FontWeights.Bold.ToOpenTypeWeight();
            SettingsItalic.IsChecked = LyricStyles.Resolve(_lyricStyleId) == FontStyles.Italic;
        }

        private void SettingsTypography_Click(object sender, RoutedEventArgs e)
        {
            // Resolve IDs from the installed catalogs; keep advanced Windows weights available.
            if (sender == SettingsBold)
            {
                var target = SettingsBold.IsChecked == true ? FontWeights.Bold : FontWeights.Normal;
                foreach (var weight in LyricWeights.All)
                    if (weight.Weight == target) { _lyricWeightId = weight.Id; break; }
            }
            else
            {
                var target = SettingsItalic.IsChecked == true ? FontStyles.Italic : FontStyles.Normal;
                foreach (var style in LyricStyles.All)
                    if (style.Style == target) { _lyricStyleId = style.Id; break; }
            }
            ApplyLyricType();
            ScheduleSave();
        }

        private void RequestSettingsTranslation(string artist, string song)
        {
            _settingsTranslationKey = $"{artist.Trim()}|{song.Trim()}|{_settingsPreferredTranslation}";
            _settingsPendingTranslation = _settingsPreferredTranslation;
            _settingsTranslationFailed = false;
            _settingsTranslationRequestedUtc = DateTime.UtcNow;
            SendCommand("TRANSLATE", _settingsPreferredTranslation);
        }

        private bool _serverTranslationActive;

        private void UpdateSettingsTranslation(string status, string language, bool translating,
            string error, string artist, string song, bool hasLyrics)
        {
            _serverTranslationActive = translating && status == "SYNCED";
            _settingsCurrentTranslation = language;
            if (status != "SYNCED")
            {
                _settingsPendingTranslation = null;
                _settingsTranslationFailed = false;
                _settingsTranslationKey = "";
            }
            if (_settingsPendingTranslation != null)
            {
                bool success = language == _settingsPendingTranslation && !translating;
                bool failed = !translating && error == _settingsPendingTranslation;
                bool timedOut = DateTime.UtcNow - _settingsTranslationRequestedUtc > TimeSpan.FromSeconds(90);
                if (success || failed || timedOut)
                {
                    _settingsTranslationFailed = failed || timedOut;
                    _settingsPendingTranslation = null;
                }
            }
            if (status == "SYNCED" && hasLyrics && _settingsPendingTranslation == null && _settingsPreferredTranslation != language)
            {
                string key = $"{artist.Trim()}|{song.Trim()}|{_settingsPreferredTranslation}";
                if (_settingsTranslationKey != key) RequestSettingsTranslation(artist, song);
            }
            SyncSettingsTranslation();
        }

        private void SyncSettingsTranslation()
        {
            if (SettingsTranslationNotice == null) return;
            foreach (var choice in new[] { TransOriginal, TransRomanized })
                choice.IsChecked = choice.Tag?.ToString() == _settingsBaseLyricsMode;
            BtnTranslateTarget.IsChecked = _settingsTranslationEnabled;
            if (_syncedTranslationTarget != _settingsTranslationTarget)
            {
                foreach (ComboBoxItem item in CmbTranslationTarget.Items)
                {
                    if (Equals(item.Tag, _settingsTranslationTarget))
                    {
                        _syncingTranslationTarget = true;
                        try { CmbTranslationTarget.SelectedItem = item; }
                        finally { _syncingTranslationTarget = false; }
                        break;
                    }
                }
                _syncedTranslationTarget = _settingsTranslationTarget;
            }
            bool pending = _settingsPendingTranslation != null;
            LyricTranslationActivity.Visibility = _settingsTranslationEnabled && _serverTranslationActive
                ? Visibility.Visible : Visibility.Collapsed;
            LyricTranslationProgress.IsIndeterminate = LyricTranslationActivity.Visibility == Visibility.Visible;
            LyricTranslationStatus.Text = SettingsText("Translating…", "Traduzindo…", "Traduciendo…", "Menerjemahkan…");
            SettingsTranslationNotice.Visibility = !pending && _settingsTranslationFailed ? Visibility.Visible : Visibility.Collapsed;
            SettingsTranslationNoticeText.Text = _settingsTranslationFailed && !pending
                ? SettingsText("Translation failed. Try again.", "Não foi possível traduzir. Tente novamente.", "No fue posible traducir. Inténtalo de nuevo.", "Terjemahan gagal. Coba lagi.")
                : SettingsText("Translating…", "Traduzindo…", "Traduciendo…", "Menerjemahkan…");
        }

        private string SettingsText(string en, string pt, string es, string id) =>
            currentAppLanguage switch { "pt" => pt, "es" => es, "id" => id, _ => en };

        private void UpdateSettingsPresentation()
        {
            if (SettingsCloseButton == null) return;
            TabSettingsLyrics.Content = SettingsText("LYRICS", "LETRAS", "LETRAS", "LIRIK");
            TabSettingsTranslate.Content = SettingsText("TRANSLATION", "TRADUÇÃO", "TRADUCCIÓN", "TERJEMAH");
            TabSettingsApp.Content = SettingsText("GENERAL", "GERAL", "GENERAL", "UMUM");
            SettingsCloseButton.ToolTip = SettingsText("Close settings", "Fechar configurações", "Cerrar ajustes", "Tutup pengaturan");
            SettingsOpacityDescription.Text = SettingsText("Background outside the window", "Fundo fora da janela", "Fondo fuera de la ventana", "Latar di luar jendela");
            LblThemeBehindLyrics.Text = SettingsText("Use theme behind lyrics", "Usar tema no fundo das letras", "Usar tema detrás de las letras", "Gunakan tema di belakang lirik");
            LblThemeBehindLyricsHint.Text = SettingsText(
                "Show the selected theme behind lyrics. Opacity controls the scenery.",
                "Exibe o tema selecionado atrás das letras. A opacidade controla o cenário.",
                "Muestra el tema seleccionado detrás de las letras. La opacidad controla el fondo.",
                "Tampilkan tema terpilih di belakang lirik. Opasitas mengatur latar.");
            ChkThemeBehindLyrics.ToolTip = LblThemeBehindLyricsHint.Text;
            SettingsFontDescription.Text = SettingsText("Keep the highlight readable", "Mantenha o destaque legível", "Mantén el texto destacado legible", "Jaga sorotan tetap terbaca");
            SettingsAdvancedTypography.Header = SettingsText("Advanced typography", "Tipografia avançada", "Tipografía avanzada", "Tipografi lanjutan");
            SettingsBold.Content = AppearanceText("Bold");
            SettingsItalic.Content = AppearanceText("Italic");
            SettingsFullLinesChoice.Content = SettingsText("Full", "Inteira", "Completa", "Penuh");
            TransOriginal.Content = "Original";
            TransRomanized.Content = SettingsText("Romanization", "Romanização", "Romanización", "Romanisasi");
            LblTranslationSource.Text = SettingsText("Source language", "Idioma original", "Idioma de origen", "Bahasa sumber");
            LblTranslationAddonsHint.Text = SettingsText(
                "Install translation models or improve Japanese romanization.",
                "Instale modelos de tradução ou melhore a romanização do japonês.",
                "Instala modelos de traducción o mejora la romanización del japonés.",
                "Pasang model terjemahan atau tingkatkan romanisasi bahasa Jepang.");
            BtnTranslationAddons.Content = SettingsText("Manage add-ons", "Gerenciar complementos", "Gestionar complementos", "Kelola add-on");
            LblTranslationTarget.Text = SettingsText("Translate to", "Traduzir para", "Traducir a", "Terjemahkan ke");
            BtnTranslateTarget.Content = SettingsText("Translate", "Traduzir", "Traducir", "Terjemahkan");
            if (CmbTranslationTarget.Items.Count == 0)
            {
                foreach (var target in TranslationTargets)
                    CmbTranslationTarget.Items.Add(new ComboBoxItem { Content = target.Label, Tag = target.Code });
                _syncedTranslationTarget = null;
            }
            RefreshOfflineTranslationTargets();
            SettingsTranslationNoticeText.Text = SettingsText("Translating…", "Traduzindo…", "Traduciendo…", "Menerjemahkan…");
            SyncSettingsSegments();
            SyncSettingsTypography();
            SyncSettingsTranslation();
        }

        private void SettingsTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton tab)
                ShowSettingsTab(tab.Tag as string ?? "lyrics");
        }

        private void ShowSettingsTab(string id)
        {
            if (id != "translate" && id != "app") id = "lyrics";
            _settingsTab = id;
            if (TabSettingsLyrics != null) TabSettingsLyrics.IsChecked = id == "lyrics";
            if (TabSettingsTranslate != null) TabSettingsTranslate.IsChecked = id == "translate";
            if (TabSettingsApp != null) TabSettingsApp.IsChecked = id == "app";
            if (SettingsPanelLyrics != null) SettingsPanelLyrics.Visibility = id == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPanelTranslate != null) SettingsPanelTranslate.Visibility = id == "translate" ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPanelApp != null) SettingsPanelApp.Visibility = id == "app" ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsLyricsScroll != null) SettingsLyricsScroll.Visibility = id == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsTranslateScroll != null) SettingsTranslateScroll.Visibility = id == "translate" ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsAppScroll != null) SettingsAppScroll.Visibility = id == "app" ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetSettingsPreviewMode(bool previewing)
        {
            _settingsPreview = previewing;
            MainBorder.Visibility = previewing ? Visibility.Hidden : Visibility.Visible;
            if (LblSettingsTitle != null) LblSettingsTitle.Visibility = previewing ? Visibility.Collapsed : Visibility.Visible;
            if (SettingsTabs != null) SettingsTabs.Visibility = previewing ? Visibility.Collapsed : Visibility.Visible;
            if (previewing)
            {
                if (SettingsPanelLyrics != null) SettingsPanelLyrics.Visibility = Visibility.Collapsed;
                if (SettingsPanelTranslate != null) SettingsPanelTranslate.Visibility = Visibility.Collapsed;
                if (SettingsPanelApp != null) SettingsPanelApp.Visibility = Visibility.Collapsed;
                if (SettingsOpacityBlock != null) SettingsOpacityBlock.Visibility = Visibility.Visible;

            }
            else
            {
                ShowSettingsTab(_settingsTab);
                SyncTimingTools();
            }
            if (SearchInputPanel != null)
            {
                bool searchOpen = SearchInputPanel.Visibility == Visibility.Visible;
                SearchInputPanel.Opacity = (previewing && searchOpen) ? 0 : 1;
                SearchInputPanel.IsHitTestVisible = !(previewing && searchOpen);
            }
            if (FestivalHubPanel != null)
            {
                bool festivalOpen = FestivalHubPanel.Visibility == Visibility.Visible;
                FestivalHubPanel.Opacity = (previewing && festivalOpen) ? 0 : 1;
                FestivalHubPanel.IsHitTestVisible = !(previewing && festivalOpen);
            }
        }

        private void OpacityPreviewTimer_Tick(object? sender, EventArgs e)
        {
            _opacityPreviewTimer.Stop();
            OpacityPreviewOverlay.Visibility = Visibility.Collapsed;
            SetSettingsPreviewMode(false);
        }

        private void SettingsPopup_Closed(object? sender, EventArgs e)
        {
            _opacityPreviewTimer.Stop();
            OpacityPreviewOverlay.Visibility = Visibility.Collapsed;
            SetSettingsPreviewMode(false);
            BtnMenu.IsChecked = false;
            isCapturingHotkey = false;
            UpdateShortcutButtonText();
            UpdateVisualState(isGhostMode);
            BtnMenu.Focus();
        }

        private static string LocalizedAlignment(string language, string alignment) =>
            language switch
            {
                "pt" => alignment switch { "left" => "Esquerda", "right" => "Direita", _ => "Centro" },
                "es" => alignment switch { "left" => "Izquierda", "right" => "Derecha", _ => "Centro" },
                "id" => alignment switch { "left" => "Kiri", "right" => "Kanan", _ => "Tengah" },
                _ => alignment switch { "left" => "Left", "right" => "Right", _ => "Center" }
            };

        private void UpdateLyricSettingsLanguage()
        {
            if (LblLyricLinesTitle == null || LblLyricAlignmentTitle == null) return;
            LblLyricLinesTitle.Text = currentAppLanguage switch
            {
                "pt" => "LINHAS DA LETRA", "es" => "LÍNEAS DE LETRA", "id" => "BARIS LIRIK", _ => "LYRIC LINES"
            };
            LblLyricAlignmentTitle.Text = currentAppLanguage switch
            {
                "pt" => "ALINHAMENTO", "es" => "ALINEACIÓN", "id" => "PERATAAN", _ => "ALIGNMENT"
            };
            if (CmbLyricLines != null)
                foreach (ComboBoxItem item in CmbLyricLines.Items)
                    if (item.Tag?.ToString() == "0")
                        item.Content = currentAppLanguage switch
                        {
                            "pt" => "Inteira", "es" => "Completa", "id" => "Penuh", _ => "Full"
                        };
            if (CmbLyricAlignment != null)
            {
                foreach (ComboBoxItem item in CmbLyricAlignment.Items)
                    item.Content = LocalizedAlignment(currentAppLanguage, item.Tag?.ToString() ?? "center");
            }
        }

        private void CmbLyricLines_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbLyricLines?.SelectedItem is not ComboBoxItem selected ||
                !int.TryParse(selected.Tag?.ToString(), out int count)) return;
            _lyricLineCount = count is 0 or 1 or 3 or 5 ? count : 3;
            SyncSettingsSegments();
            RefreshLyricDisplay();
            _readingFollowing = true;
            _readingManualUntil = DateTime.MinValue;
            if (!_loadingSettings) ScheduleSave();
        }

        private void CmbLyricAlignment_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbLyricAlignment?.SelectedItem is not ComboBoxItem selected) return;
            string value = selected.Tag?.ToString() ?? "center";
            _lyricAlignment = value is "left" or "right" ? value : "center";
            SyncSettingsSegments();
            RefreshLyricDisplay();
            if (!_loadingSettings) ScheduleSave();
        }

        private void RefreshLyricDisplay()
        {
            if (LblCurrent == null || LblPrevious == null || LblNext == null ||
                LblPrevious2 == null || LblNext2 == null || LblCurrentOriginal == null) return;

            TextAlignment align = _lyricAlignment switch
            {
                "left" => TextAlignment.Left, "right" => TextAlignment.Right, _ => TextAlignment.Center
            };
            foreach (TextBlock label in new[] { LblPrevious2, LblPrevious, LblCurrent,
                         LblCurrentOriginal, LblNext, LblNext2 })
            {
                label.TextAlignment = align;
                label.HorizontalAlignment = HorizontalAlignment.Stretch;
            }

            if (LyricsReadingView != null)
            {
                bool fullReading = _lyricLineCount == 0 && !isManualSyncMode &&
                    currentAppStatus != "IDLE" && currentAppStatus != "LISTENING" &&
                    currentAppStatus != "SEARCHING" && _visibleLyrics?.Count > 0;
                LyricsReadingView.Visibility = fullReading ? Visibility.Visible : Visibility.Collapsed;
                if (fullReading)
                {
                    LyricsNormalView.Visibility = Visibility.Collapsed;
                    UpdateReadingLineStyles();
                }
                else if (!isManualSyncMode && currentAppStatus != "LISTENING" && currentAppStatus != "SEARCHING")
                    LyricsNormalView.Visibility = Visibility.Visible;
            }
            foreach (var label in _readingLines) label.TextAlignment = align;

            bool showSides = _lyricLineCount >= 3;
            bool showOuter = _lyricLineCount == 5;
            LblPrevious.Visibility = showSides ? Visibility.Visible : Visibility.Collapsed;
            LblNext.Visibility = showSides ? Visibility.Visible : Visibility.Collapsed;
            LblPrevious2.Visibility = showOuter ? Visibility.Visible : Visibility.Collapsed;
            LblNext2.Visibility = showOuter ? Visibility.Visible : Visibility.Collapsed;

            if (showOuter && _visibleLyrics != null && _currentLyricIndex >= 0)
            {
                int index = _currentLyricIndex;
                LblPrevious2.Text = index >= 2 && index - 2 < _visibleLyrics.Count
                    ? _visibleLyrics[index - 2].Text : "";
                LblNext2.Text = index + 2 < _visibleLyrics.Count
                    ? _visibleLyrics[index + 2].Text : "";
            }
            else
            {
                LblPrevious2.Text = "";
                LblNext2.Text = "";
            }
        }

        // Full lyrics: display-only ScrollViewer separate from manual synchronization ListBox.
        private void RebuildReadingLines()
        {
            if (LyricsReadingPanel == null) return;
            LyricsReadingPanel.Children.Clear();
            _readingLines.Clear();
            _readingHighlighted = -1;
            _readingLastScrolled = -1;
            if (_visibleLyrics == null) return;
            foreach (var lyric in _visibleLyrics)
            {
                var line = new TextBlock
                {
                    Text = lyric.Text,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = _lyricAlignment == "left" ? TextAlignment.Left :
                        _lyricAlignment == "right" ? TextAlignment.Right : TextAlignment.Center,
                    FontSize = Math.Max(12, SldFontSize?.Value ?? 26) * 0.72,
                    Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 160)),
                    FontWeight = FontWeights.Normal,
                    Margin = new Thickness(0, 5, 0, 5)
                };
                _readingLines.Add(line);
                LyricsReadingPanel.Children.Add(line);
            }
            _readingFollowing = true;
            _readingManualUntil = DateTime.MinValue;
            if (BtnResumeLyricsFollow != null) BtnResumeLyricsFollow.Visibility = Visibility.Collapsed;
            UpdateReadingLineStyles();
        }

        private void UpdateReadingLineStyles()
        {
            if (_readingLines.Count == 0) return;
            int idx = _currentLyricIndex;
            if (idx < 0 || idx >= _readingLines.Count) return;
            if (_readingHighlighted != idx)
            {
                if (_readingHighlighted >= 0 && _readingHighlighted < _readingLines.Count)
                {
                    var old = _readingLines[_readingHighlighted];
                    old.Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 160));
                    old.FontWeight = FontWeights.Normal;
                }
                var current = _readingLines[idx];
                current.Foreground = LblCurrent.Foreground;
                current.FontWeight = FontWeights.Bold;
                _readingHighlighted = idx;
            }
            if (_readingFollowing && _readingLastScrolled != idx && DateTime.UtcNow >= _readingManualUntil &&
                LyricsReadingView?.Visibility == Visibility.Visible)
            {
                _readingLastScrolled = idx;
                var target = _readingLines[idx];
                target.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!target.IsLoaded || !_readingFollowing || LyricsReadingScroll == null) return;
                    var pos = target.TransformToAncestor(LyricsReadingPanel).Transform(new Point(0, 0));
                    LyricsReadingScroll.ScrollToVerticalOffset(Math.Max(0,
                        pos.Y - (LyricsReadingScroll.ViewportHeight - target.ActualHeight) / 2));
                }), DispatcherPriority.Background);
            }
        }

        private void LyricsReadingScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            _readingFollowing = false;
            _readingManualUntil = DateTime.MaxValue; // Resume only when user requests it.
            BtnResumeLyricsFollow.Visibility = Visibility.Visible;
        }

        private void BtnResumeLyricsFollow_Click(object sender, RoutedEventArgs e)
        {
            _readingFollowing = true;
            _readingLastScrolled = -1;
            _readingManualUntil = DateTime.MinValue;
            BtnResumeLyricsFollow.Visibility = Visibility.Collapsed;
            UpdateReadingLineStyles();
        }

        private void SldFontSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            ApplyFontScale(e.NewValue);
            if (!_loadingSettings) ScheduleSave();
        }

        private void ApplyFontScale(double fontSize)
        {
            // Scale only lyrics; preserve all menu, dock and support button dimensions.
            // Direct font sizes keep wrapping based on the real available width.
            double scale = Math.Max(0.1, fontSize / 26.0);
            if (LblCurrent != null) LblCurrent.FontSize = fontSize;
            if (LblPrevious2 != null) LblPrevious2.FontSize = 14 * scale;
            if (LblNext2 != null) LblNext2.FontSize = 14 * scale;
            if (LblPrevious != null) LblPrevious.FontSize = 14 * scale;
            if (LblNext != null) LblNext.FontSize = 14 * scale;
            if (LblCurrentOriginal != null) LblCurrentOriginal.FontSize = 14 * scale;
            if (FullLyricsList != null) FullLyricsList.FontSize = 16 * scale;
            foreach (var line in _readingLines) line.FontSize = Math.Max(12, fontSize * 0.72);
            UpdateSupportBarLayout();
        }

        private void UpdateSupportBarLayout()
        {
            if (SupportBar == null || TxtSupportPrompt == null || BtnDonate == null || BtnRate == null || BtnFeedback == null) return;
            if (!uiStrings.TryGetValue(currentAppLanguage, out var t)) return;

            // Compact support controls according to window width, not lyric font size.
            double w = ActualWidth > 0 ? ActualWidth : Width;
            bool compact = w < 620;
            bool showPrompt = w >= 800;

            TxtSupportPrompt.Text = t["SupportPrompt"];
            TxtSupportPrompt.Visibility = showPrompt ? Visibility.Visible : Visibility.Collapsed;
            SupportDivider.Visibility = showPrompt ? Visibility.Visible : Visibility.Collapsed;

            BtnStoreUpdate.ToolTip = t["StoreUpdate"];

            BtnDonate.Content = compact ? "" : t["SupportDonate"];
            BtnRate.Content = compact ? "" : t["SupportRate"];
            BtnFeedback.Content = compact ? "" : t["SupportFeedback"];
            var pad = compact ? new Thickness(7, 0, 7, 0) : new Thickness(9, 0, 9, 0);
            BtnDonate.Padding = BtnRate.Padding = BtnFeedback.Padding = pad;
#if OFFICIAL_STORE_BUILD
            UpdateCommunityChrome(compact, pad);
#endif
        }

        private void BtnResetFont_Click(object sender, RoutedEventArgs e)
        {
            if (SldFontSize != null)
                SldFontSize.Value = 26;
        }
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(HwndHook);
            RegisterCurrentHotkey();
        }

        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            if (msg == WM_HOTKEY && wParam.ToInt32() == LOCK_HOTKEY_ID)
            {
                if (currentAppStatus != "IDLE") ToggleLock(!isLocked);
                handled = true;
            }
            return IntPtr.Zero;
        }

        private bool RegisterCurrentHotkey()
        {
            if (_hwndSource == null || lockHotKeyVk == 0) return false;
            return RegisterHotKey(_hwndSource.Handle, LOCK_HOTKEY_ID, lockHotkeyModifiers, lockHotKeyVk);
        }

        private void UnregisterCurrentHotkey()
        {
            if (_hwndSource != null) UnregisterHotKey(_hwndSource.Handle, LOCK_HOTKEY_ID);
        }

        private void BtnLockOverlay_Click(object sender, RoutedEventArgs e) => ToggleLock(BtnLockOverlay.IsChecked == true);

        private void ToggleLock(bool lockState)
        {
            if (currentAppStatus == "IDLE") return;
            isLocked = lockState;
            BtnLockOverlay.IsChecked = lockState;

            ApplySkipGlyph(ImgLockIcon, lockState ? _icoLock : _icoLockOpen);

            if (isLocked)
            {
                if (_lockWin != null) ApplySkipGlyph(_lockWin.Icon, _icoLock);
                UpdateVisualState(true);
            }
            else
            {
                _ghostTimer.Stop();
                UpdateVisualState(false);
            }
            ScheduleSave();
        }

        private void BtnSetLockShortcut_Click(object sender, RoutedEventArgs e)
        {
            isCapturingHotkey = true;
            BtnSetLockShortcut.Content = uiStrings[currentAppLanguage]["LockCapturing"];
        }



        private void BtnSetLockShortcut_KeyDown(object sender, KeyEventArgs e)
        {
            if (!isCapturingHotkey) return;
            e.Handled = true;

            if (e.Key == Key.Escape)
            {
                isCapturingHotkey = false;
                UpdateShortcutButtonText();
                return;
            }

            if (e.Key == Key.Delete || e.Key == Key.Back)
            {
                isCapturingHotkey = false;
                UnregisterCurrentHotkey();
                lockHotKeyVk = 0;
                lockHotkeyModifiers = 0;
                UpdateShortcutButtonText();
                ScheduleSave();
                return;
            }

            Key key = (e.Key == Key.System ? e.SystemKey : e.Key);

            if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt || key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin)
                return;

            uint mods = 0;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= 0x0002;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= 0x0001;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= 0x0004;

            if (mods == 0) return;

            isCapturingHotkey = false;
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);

            UnregisterCurrentHotkey();
            lockHotKeyVk = vk;
            lockHotkeyModifiers = mods;

            if (!RegisterCurrentHotkey())
            {
                AlertDark(uiStrings[currentAppLanguage]["HotkeyFailed"]);
                lockHotKeyVk = 0; lockHotkeyModifiers = 0;
            }

            UpdateShortcutButtonText();
            ScheduleSave();
        }

        private void UpdateShortcutButtonText()
        {
            if (lockHotKeyVk == 0)
            {
                BtnSetLockShortcut.Content = uiStrings[currentAppLanguage]["LockNone"];
                return;
            }

            var parts = new List<string>();
            if ((lockHotkeyModifiers & 0x0002) != 0) parts.Add("Ctrl");
            if ((lockHotkeyModifiers & 0x0001) != 0) parts.Add("Alt");
            if ((lockHotkeyModifiers & 0x0004) != 0) parts.Add("Shift");

            Key key = KeyInterop.KeyFromVirtualKey((int)lockHotKeyVk);
            parts.Add(key.ToString());

            BtnSetLockShortcut.Content = string.Join(" + ", parts);
        }

        public MainWindow()
        {

            const string appName = "FrontLineLyrics_UniqueMutex";
            _appMutex = new Mutex(true, appName, out bool createdNew);
            if (!createdNew)
            {
                Application.Current.Shutdown();
                return;
            }

            CrashReporter.Install();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownEngine();
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                    CrashReporter.Log(ex, "AppDomain.UnhandledException", terminating: e.IsTerminating);
                ShutdownEngine();
            };

            _welcomeWasShownAtLaunch = Telemetry.WelcomeShown;
            InitializeComponent();
            SettingsPopup.CustomPopupPlacementCallback = PlaceSettingsPopup;
            this.StateChanged += MainWindow_StateChanged;
            Loaded += MainWindow_Loaded;
            LocationChanged += (_, _) => { ScheduleSave(); RepositionSettingsPopup(); };
            SizeChanged += (_, _) => { ScheduleSave(); UpdateSupportBarLayout(); RepositionSettingsPopup(); };
            _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); PersistSettings(); };

            RestoreFontAndAuto();
            InitAppearance();
            InitExpandedSettingsTelemetry();
            InitSearchHistory();
            InitFestivalMode();

            _mouseTracker.Tick += MouseTracker_Tick;
            BtnLockOverlay.Visibility = Visibility.Collapsed;
            ShowLockWin(false);
            _mouseTracker.Start();
            _ghostTimer.Tick += GhostTimer_Tick;
            _opacityPreviewTimer.Tick += OpacityPreviewTimer_Tick;
        }

        private void SetListenReady(bool ready)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => SetListenReady(ready)));
                return;
            }
            _listenReady = ready;
            BtnListenBig.IsEnabled = ready;
            BtnListenSide.IsEnabled = ready;
            ListenNormalBig.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            ListenNormalSide.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            ListenLoadingBig.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            ListenLoadingSide.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            var tooltip = ready ? uiStrings[currentAppLanguage]["TipListen"] : uiStrings[currentAppLanguage]["ListenStartingTip"];
            BtnListenBig.ToolTip = tooltip;
            BtnListenSide.ToolTip = tooltip;
        }

        // Visual-only debug (not a network simulation): Ctrl+Shift+F8 cycles the
        // notices. Enable with FRONTLINE_SERVICE_PREVIEW=1 in launchSettings.json.
        private int _servicePreviewStep;
        private bool ServicePreviewEnabled =>
            Environment.GetEnvironmentVariable("FRONTLINE_SERVICE_PREVIEW") == "1";

        private void ServicePreview_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!ServicePreviewEnabled || e.Key != Key.F8 ||
                (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) !=
                (ModifierKeys.Control | ModifierKeys.Shift)) return;
            _servicePreviewStep = (_servicePreviewStep + 1) % 3;
            ApplyLyricsServiceStatus(_servicePreviewStep == 1 ? "service_offline" :
                _servicePreviewStep == 2 ? "connection_error" : "ok");
            e.Handled = true;
        }

        private void UpdateLyricsWaitHint(string status, string artist, string song, bool festivalMode)
        {
            bool searching = status == "SEARCHING";
            bool identifiedListening = status == "LISTENING"
                && !string.IsNullOrWhiteSpace(song)
                && !string.IsNullOrWhiteSpace(artist);
            bool pending = !festivalMode && (searching || identifiedListening);
            string key = (artist ?? "").Trim().ToLowerInvariant() + "|" +
                         (song ?? "").Trim().ToLowerInvariant();

            if (!pending)
            {
                _lyricsWaitStartUtc = DateTime.MinValue;
                _lyricsWaitTrackKey = "";
                _lyricsWaitActive = false;
                LblLyricsWaitHint.Visibility = Visibility.Collapsed;
                return;
            }
            if (!_lyricsWaitActive || key != _lyricsWaitTrackKey)
            {
                _lyricsWaitActive = true;
                _lyricsWaitTrackKey = key;
                _lyricsWaitStartUtc = DateTime.UtcNow;
            }
            bool show = DateTime.UtcNow - _lyricsWaitStartUtc >= TimeSpan.FromSeconds(10);
            LblLyricsWaitHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
                LblLyricsWaitHint.Text = currentAppLanguage switch
                {
                    "pt" => "O servidor de letras pode estar instável. Ainda estamos tentando…",
                    "es" => "El servidor de letras podría estar fallando. Seguimos intentando…",
                    "id" => "Server lirik mungkin sedang bermasalah. Masih mencoba…",
                    _ => "The lyrics server may be having issues. Still trying…"
                };
        }

        private void ApplyLyricsServiceStatus(string status)
        {
            if (ServicePreviewEnabled && _servicePreviewStep != 0)
                status = _servicePreviewStep == 1 ? "service_offline" : "connection_error";
            if (status != "service_offline" && status != "connection_error") status = "ok";
            bool changed = status != _lyricsServiceStatus;
            _lyricsServiceStatus = status;
            bool available = status == "ok";
            LyricsServiceNotice.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
            if (available) return;

            string language = currentAppLanguage;
            bool service = status == "service_offline";
            string message = service
                ? language switch
                {
                    "pt" => "Fonte de letras temporariamente indisponível: Estamos planejando a criação de um servidor próprio para oferecer mais estabilidade e independência ao projeto.",
                    "es" => "Fuente de letras temporalmente no disponible: Estamos planeando crear un servidor propio para ofrecer mayor estabilidad e independencia al proyecto.",
                    "id" => "Sumber lirik sementara tidak tersedia: Kami berencana membuat server sendiri agar layanan lebih stabil dan mandiri.",
                    _ => "Lyrics source temporarily unavailable: We're planning our own server to make the project more stable and independent."
                }
                : language switch
                {
                    "pt" => "Verifique sua conexão com a internet.",
                    "es" => "Comprueba tu conexión a Internet.",
                    "id" => "Periksa koneksi internet Anda.",
                    _ => "Check your internet connection."
                };
            LyricsServiceMessage.Text = message;
            BtnLyricsServiceSupport.Visibility = service ? Visibility.Visible : Visibility.Collapsed;
            BtnLyricsServiceSupport.Content = language switch
            {
                "pt" => "Apoie <3", "es" => "Apoya <3", "id" => "Dukung <3", _ => "Support <3"
            };
            LyricsServiceIcon.Source = LoadSkipIcon(service ? "cloud_off" : "wifi_off");
            if (changed) CrashReporter.LogBreadcrumb("lyrics.service", status);
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            string[] args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && int.TryParse(args[1], out _))
                serverPort = args[1];

            RestoreWindowPlacement();

            LoadAppIcon();

            LoadSkipIcons();
            LoadCoverArt("");
            UpdateVisualState(false);
            ApplyUILanguage(currentAppLanguage);

            SetListenReady(false);
            StartPythonServer();
            _ = Task.Run(() => ConnectWebSocket(), _shutdown.Token);
            InitTelemetry();
            _ = CheckForStoreUpdateAsync(args);
#if OFFICIAL_STORE_BUILD
            InitializeCommunity();
#endif
            if (!_welcomeWasShownAtLaunch)
                AppSettings.SetString("LastSeenReleaseNotesVersion", ReleaseNotesWindow.CurrentVersion);
            else
                Dispatcher.BeginInvoke(new Action(ShowNewVersionNotesIfNeeded), DispatcherPriority.ApplicationIdle);
        }

        private async Task CheckForStoreUpdateAsync(string[] args)
        {
#if DEBUG
            if (args.Contains("--simulate-update", StringComparer.OrdinalIgnoreCase))
            {
                BtnStoreUpdate.Visibility = Visibility.Visible;
                return;
            }
#endif
            try
            {
                // With a null buffer, Windows reports the required size only for a packaged app.
                const int ErrorInsufficientBuffer = 122;
                uint packageFullNameLength = 0;
                if (GetCurrentPackageFullName(ref packageFullNameLength, IntPtr.Zero) != ErrorInsufficientBuffer)
                    return;

                string currentPackageFamily = Package.Current.Id.FamilyName;
                var context = StoreContext.GetDefault();
                WinRT.Interop.InitializeWithWindow.Initialize(context, new WindowInteropHelper(this).Handle);
                var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();
                if (!_shuttingDown && updates.Any(update =>
                    string.Equals(update.Package.Id.FamilyName, currentPackageFamily, StringComparison.OrdinalIgnoreCase)))
                {
                    BtnStoreUpdate.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "CheckForStoreUpdate");
            }
        }

        private void StartPythonServer()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string serverExePath = System.IO.Path.Combine(baseDir, "FrontlineServer", "FrontlineServer.exe");

                if (!File.Exists(serverExePath))
                {
                    string solutionDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, @"..\..\..\.."));
                    serverExePath = System.IO.Path.Combine(solutionDir, "FrontlineServer", "dist", "FrontlineServer", "FrontlineServer.exe");
                }

                if (!File.Exists(serverExePath))
                {
                    CrashReporter.Info($"Motor de áudio ausente: {serverExePath}");
                    MessageBox.Show($"O motor de áudio não foi encontrado em:\n{serverExePath}", "Erro de Inicialização", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                KillOrphanServers(serverExePath);

                ProcessStartInfo psi = new()
                {
                    FileName = serverExePath,
                    Arguments = $"{serverPort} {Environment.ProcessId}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardError = false,
                    RedirectStandardOutput = false
                };

                psi.Environment["FRONTLINE_ADDONS_DIR"] = AddonsDirectory;
                _addonsServerExecutable = serverExePath;
                pythonServerProcess = new() { StartInfo = psi, EnableRaisingEvents = true };
                pythonServerProcess.Exited += PythonServer_Exited;
                pythonServerProcess.Start();
                ChildProcessJob.Attach(pythonServerProcess);
                CrashReporter.LogBreadcrumb("FrontlineServer.start", $"pid={pythonServerProcess.Id}");
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "StartPythonServer");
                MessageBox.Show($"Falha ao iniciar o processo do servidor: {ex.Message}", "Erro Crítico", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static void KillOrphanServers(string expectedExePath)
        {
            string expected = System.IO.Path.GetFullPath(expectedExePath);
            foreach (var p in Process.GetProcessesByName("FrontlineServer"))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (path != null &&
                        string.Equals(System.IO.Path.GetFullPath(path), expected,
                                      StringComparison.OrdinalIgnoreCase))
                    {
                        CrashReporter.Info($"Matando FrontlineServer órfão (PID {p.Id})");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
                catch (Exception ex) { CrashReporter.Log(ex, "KillOrphanServers"); }
                finally { p.Dispose(); }
            }
        }

        private void PythonServer_Exited(object? sender, EventArgs e)
        {
            if (_shuttingDown) return;
            int code = -1;
            try { code = pythonServerProcess?.ExitCode ?? -1; } catch { }
            CrashReporter.LogPythonExit(code);

            if (_pythonRestartCount >= MaxPythonRestarts)
            {
                CrashReporter.Info("FrontlineServer: limite de reinícios atingido.");
                return;
            }

            _pythonRestartCount++;
            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_shuttingDown) return;
                    CrashReporter.Info($"Reiniciando FrontlineServer (tentativa {_pythonRestartCount}).");
                    StartPythonServer();
                });
            }
            catch (Exception ex) { CrashReporter.Log(ex, "PythonServer_Exited"); }
        }

        private void ShutdownEngine()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            try { _shutdown.Cancel(); } catch { }
            KillPythonServer();
            try { _webSocket?.Abort(); } catch { }
            try { _appMutex?.ReleaseMutex(); _appMutex?.Dispose(); } catch { }
            _appMutex = null;
        }

        private void KillPythonServer()
        {
            var proc = pythonServerProcess;
            pythonServerProcess = null;
            if (proc == null) return;
            try { proc.Exited -= PythonServer_Exited; } catch { }
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(true);
                    proc.WaitForExit(2000);
                }
                proc.Dispose();
            }
            catch (Exception ex) { CrashReporter.Log(ex, "KillPythonServer"); }
        }

        protected override void OnClosed(EventArgs e)
        {
#if OFFICIAL_STORE_BUILD
            StopCommunity();
#endif
            _saveTimer.Stop();
            PersistFestivalOnExit();
            PersistSettings();
            _mouseTracker.Stop();
            _ghostTimer.Stop();
            _opacityPreviewTimer.Stop();
            ShutdownEngine();
            base.OnClosed(e);
        }

        private void ApplyUILanguage(string lang)
        {
            if (!uiStrings.TryGetValue(lang, out var t)) return;
            currentAppLanguage = lang;
            ApplyLyricsServiceStatus(_lyricsServiceStatus);

            TxtListenBig.Text = t["Listen"];
            TxtListenLoadingBig.Text = t["ListenStarting"];
            TxtListenLoadingSide.Text = t["ListenStarting"];
            TxtSearchBig.Text = t["Search"];
            TxtListenSide.Text = t["SideListen"];
            TxtResetSide.Text = t["SideClear"];
            BtnAutoSide.Content = t["Auto"];
            LblManualSearchTitle.Text = t["ManualSearch"];
            LblArtistSearch.Text = t["Artist"];
            LblSongSearch.Text = t["Song"];
            BtnFindSearch.Content = t["Find"];
            LblSettingsTitle.Text = t["Settings"];
            if (TabSettingsLyrics != null) TabSettingsLyrics.Content = t["SettingsTabLyrics"];
            if (TabSettingsTranslate != null) TabSettingsTranslate.Content = t["SettingsTabTranslate"];
            if (TabSettingsApp != null) TabSettingsApp.Content = t["SettingsTabApp"];

            LblTranslateTitle.Text = t["Translate"];
            if (LblAppLangTitle != null) LblAppLangTitle.Text = t["UILang"];
            LblKeepOriginal.Text = t["KeepOriginal"];
            LblPreviewTag.Text = t["PreviewLabel"];
            UpdateSupportBarLayout();
            LblSearchHistoryTitle.Text = t["SearchHistory"];
            LblSearchHistoryEmpty.Text = t["HistoryEmpty"];
            LblFontSizeTitle.Text = t["FontSizeTitle"];
            UpdateLyricSettingsLanguage();
            LblBgOpacityTitle.Text = t["BgOpacityTitle"];
            LblLockShortcutTitle.Text = t["LockShortcutTitle"];
            LblLockShortcutHint.Text = t["LockShortcutHint"];
            UpdateShortcutButtonText();
            ApplyAppearanceLanguage();
            ApplyTelemetryLanguage();
            UpdateTelemetrySettingsDisclosure();
            SyncLanguagePicker(lang);
            UpdateSettingsPresentation();
            ApplyButtonTooltips(t);
            ApplyFestivalUiLanguage();
            RefreshHistoryHeaders();
            RefreshHistoryDateLabels();

            if (currentAppStatus == "LISTENING") LblLoadingText.Text = t["Listening"];
            else if (currentAppStatus == "SEARCHING") LblLoadingText.Text = t["Searching"];
            if (LblLyricsWaitHint.Visibility == Visibility.Visible)
                UpdateLyricsWaitHint(currentAppStatus, LblArtistName.Text, LblSongTitle.Text, false);
            if (!_loadingSettings)
                AppSettings.SetString("AppLanguage", lang);
        }

        private void SyncLanguagePicker(string lang)
        {
            if (CmbAppLang == null) return;
            _syncingLangPicker = true;
            try
            {
                foreach (var obj in CmbAppLang.Items)
                {
                    if (obj is ComboBoxItem item && item.Tag as string == lang)
                    {
                        CmbAppLang.SelectedItem = item;
                        break;
                    }
                }
            }
            finally { _syncingLangPicker = false; }
        }

        private void CmbAppLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _loadingSettings || _syncingLangPicker) return;
            if (CmbAppLang?.SelectedItem is ComboBoxItem item && item.Tag is string lang)
                ApplyUILanguage(lang);
        }

        private void CmbAppLang_DropDownOpened(object sender, EventArgs e)
        {
            if (SettingsPopup != null) SettingsPopup.StaysOpen = true;
        }

        private void CmbAppLang_DropDownClosed(object sender, EventArgs e)
        {
            if (SettingsPopup != null) SettingsPopup.StaysOpen = true;
        }

        private void ApplyButtonTooltips(Dictionary<string, string> t)
        {
            BtnListenBig.ToolTip = t["TipListen"];
            BtnSearchBig.ToolTip = t["TipSearch"];
            BtnFestivalBig.ToolTip = t["TipFestival"];
            BtnHelpHome.ToolTip = t["TipHelp"];
            BtnReleaseNotes.ToolTip = t["ReleaseNotesTooltip"];

            BtnOverlayBack.ToolTip = t["TipBack"];
            BtnMenu.ToolTip = t["TipSettings"];
            BtnMinimize.ToolTip = t["TipMinimize"];
            BtnRestore.ToolTip = t["TipRestore"];
            BtnCloseTop.ToolTip = t["TipClose"];
            BtnPrevTrack.ToolTip = t["PrevTrack"];
            BtnNextTrack.ToolTip = t["NextTrack"];
            BtnListenSide.ToolTip = t["TipListen"];
            SetListenReady(_listenReady);
            BtnAutoSide.ToolTip = t["TipAuto"];
            BtnResetSide.ToolTip = t["TipClear"];
            BtnSearchSide.ToolTip = t["TipSearch"];
            BtnFestivalPrevTrack.ToolTip = t["FestivalPrevSong"];
            BtnFestivalNextTrack.ToolTip = t["FestivalNextSong"];
            BtnFestivalPrevLine.ToolTip = t["FestivalPrevLine"];
            BtnFestivalNextLine.ToolTip = t["FestivalNextLine"];
            BtnFestivalEdit.ToolTip = t["TipFestivalEdit"];
            BtnFestivalStop.ToolTip = t["TipFestivalStop"];
            if (BtnFestivalAdvance != null) BtnFestivalAdvance.ToolTip = t["TipFestivalContinue"];
            BtnFestivalSearch.ToolTip = t["TipSearch"];
            BtnFindSearch.ToolTip = t["TipFind"];
            BtnFestivalCreate.ToolTip = HasSetlistApiKey ? t["TipFestivalSearch"] : t["TipFestivalCreate"];
            BtnFestivalCreateFromResult.ToolTip = t["TipFestivalCreateFromResult"];
            BtnFestivalSaveKey.ToolTip = t["TipFestivalSaveKey"];
            BtnFestivalStart.ToolTip = _festivalModeActive ? t["TipFestivalDone"] : t["TipFestivalStart"];
            BtnFestivalAddSong.ToolTip = t["TipFestivalAdd"];

            BtnDonate.ToolTip = t["TipSupportDonate"];
            BtnRate.ToolTip = t["TipSupportRate"];
            BtnFeedback.ToolTip = t["TipSupportFeedback"];
            BtnLockOverlay.ToolTip = t["TipLock"];
            _lockWin?.SetTip(t["TipUnlock"]);
        }


        private void GhostTimer_Tick(object? sender, EventArgs e) { _ghostTimer.Stop(); if (currentAppStatus != "IDLE") SetGhostMode(true); }

        private void SetGhostMode(bool enable)
        {
            if (isGhostMode == enable || isResizing) return;
            UpdateVisualState(enable);
        }

        private void SetWindowStyle(IntPtr hwnd, bool makeTransparent, bool noActivate)
        {
            int GWL_EXSTYLE = -20;
            long currentStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            long newStyle = currentStyle;
            if (makeTransparent) newStyle |= 0x20L; else newStyle &= ~0x20L;
            if (noActivate) newStyle |= 0x08000000L; else newStyle &= ~0x08000000L;
            if (newStyle != currentStyle) SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(newStyle));
        }

        private void MouseTracker_Tick(object? sender, EventArgs e)
        {
            if (currentAppStatus == "IDLE" || BtnMenu.IsChecked == true || SearchInputPanel.Visibility == Visibility.Visible || FestivalHubPanel.Visibility == Visibility.Visible || isResizing)
            {
                BtnLockOverlay.Visibility = Visibility.Collapsed;
                _ghostTimer.Stop();
                if (isGhostMode && !isLocked) SetGhostMode(false);
                return;
            }

            GetCursorPos(out Win32Point p);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            if (GetWindowRect(hwnd, out RECT rect))
            {
                bool isMouseOverApp = (p.X >= rect.Left && p.X <= rect.Right && p.Y >= rect.Top && p.Y <= rect.Bottom);

                if (isLocked)
                {
                    BtnLockOverlay.Visibility = Visibility.Collapsed;
                    SetWindowStyle(hwnd, true, true);
                    ShowLockWin(isMouseOverApp);
                    return;
                }

                ShowLockWin(false);

                BtnLockOverlay.Visibility = isMouseOverApp ? Visibility.Visible : Visibility.Collapsed;

                if (isMouseOverApp)
                {
                    _ghostTimer.Stop();
                    if (isGhostMode) SetGhostMode(false);
                }
                else
                {
                    if (!isGhostMode && !_ghostTimer.IsEnabled) _ghostTimer.Start();
                }
            }
        }

        private void UpdateVisualState(bool enableGhost)
        {
#if OFFICIAL_STORE_BUILD
            if (currentAppStatus != "IDLE") CommunityClose();
#endif
            if (isResizing) return;
            isGhostMode = enableGhost && SettingsPopup?.IsOpen != true;
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            if (currentAppStatus == "IDLE" || SearchInputPanel.Visibility == Visibility.Visible || FestivalHubPanel.Visibility == Visibility.Visible)
            {
                SetWindowStyle(hwnd, false, false);
                MainBorder.Background = new SolidColorBrush(Color.FromArgb(255, 10, 10, 10));
                MainBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255));
                SidePanelCol.Width = new GridLength(35, GridUnitType.Star);
                ContentPanelCol.Width = new GridLength(65, GridUnitType.Star);
                SidePanel.Visibility = Visibility.Visible;
                ResizeGrip.Visibility = Visibility.Visible;
                TopRightControls.Visibility = Visibility.Visible;
                PlayingControls.Visibility = Visibility.Collapsed;
            }
            else if ((isGhostMode || isLocked) && SettingsPopup?.IsOpen != true)
            {
                SetWindowStyle(hwnd, true, isLocked);

                byte alpha = (byte)(255 * bgOpacity);
                MainBorder.Background = new SolidColorBrush(Color.FromArgb(alpha, 5, 5, 5));
                MainBorder.BorderBrush = Brushes.Transparent;
                SidePanelCol.Width = new GridLength(0);
                ContentPanelCol.Width = new GridLength(100, GridUnitType.Star);
                SidePanel.Visibility = Visibility.Collapsed;
                ResizeGrip.Visibility = Visibility.Collapsed;
                TopRightControls.Visibility = Visibility.Collapsed;
                PlayingControls.Visibility = Visibility.Collapsed;
            }
            else
            {
                SetWindowStyle(hwnd, false, false);
                MainBorder.Background = new SolidColorBrush(Color.FromArgb(255, 10, 10, 10));
                MainBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255));
                SidePanelCol.Width = new GridLength(35, GridUnitType.Star);
                ContentPanelCol.Width = new GridLength(65, GridUnitType.Star);
                SidePanel.Visibility = Visibility.Visible;
                ResizeGrip.Visibility = Visibility.Visible;
                TopRightControls.Visibility = Visibility.Visible;
                PlayingControls.Visibility = Visibility.Visible;
            }

            if (SettingsPopup?.IsOpen == true)
            {
                TopRightControls.Visibility = Visibility.Collapsed;
            }
            SyncTimingTools();
            RefreshSeasonalChrome();
        }

        private bool TimingToolsAllowed()
        {
            if (isGhostMode || isResizing) return false;
            if (currentAppStatus != "SYNCED") return false;
            if (SearchInputPanel.Visibility == Visibility.Visible) return false;
            if (FestivalHubPanel.Visibility == Visibility.Visible) return false;
            if (FestivalAdvanceView?.Visibility == Visibility.Visible) return false;
            if (_festivalModeActive) return true;
            return !_playerClock;
        }

        private void SyncTimingTools()
        {
            if (_settingsPreview) return;
            bool show = TimingToolsAllowed();
            if (FestivalLineSkip != null)
                FestivalLineSkip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (BtnManualClockSide != null)
            {
                BtnManualClockSide.Visibility = _manualClockAvailable && !isGhostMode && !isResizing
                    ? Visibility.Visible : Visibility.Collapsed;
                BtnManualClockSide.IsChecked = _manualClockOverride;
            }
            if (!show && isManualSyncMode && !_festivalAwaitingFirstTap)
            {
                isManualSyncMode = false;
                if (FullLyricsList != null) FullLyricsList.Visibility = Visibility.Collapsed;
                RefreshLyricDisplay();
            }
        }

        private void SyncFestivalLineSkip() => SyncTimingTools();

        private void ResizeGrip_DragStarted(object sender, DragStartedEventArgs e)
        {
            if (currentAppStatus != "IDLE" && SearchInputPanel.Visibility != Visibility.Visible && FestivalHubPanel.Visibility != Visibility.Visible)
            {
                isResizing = true;
                SidePanelCol.Width = new GridLength(0);
                ContentPanelCol.Width = new GridLength(100, GridUnitType.Star);
                SidePanel.Visibility = Visibility.Collapsed;
                PlayingControls.Visibility = Visibility.Collapsed;
                TopRightControls.Visibility = Visibility.Collapsed;
                if (FestivalLineSkip != null) FestivalLineSkip.Visibility = Visibility.Collapsed;
                MainBorder.Background = new SolidColorBrush(Color.FromArgb((byte)(255 * bgOpacity), 5, 5, 5));
                MainBorder.BorderBrush = Brushes.Transparent;
                RefreshSeasonalChrome();
            }
        }

        private void ResizeGrip_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            isResizing = false;
            if (currentAppStatus != "IDLE" && SearchInputPanel.Visibility != Visibility.Visible && FestivalHubPanel.Visibility != Visibility.Visible)
                UpdateVisualState(isGhostMode);
        }

        private async Task ConnectWebSocket()
        {
            var buffer = new byte[8192];
            using var message = new MemoryStream();

            while (!_shutdown.IsCancellationRequested)
            {
                _webSocket = new ClientWebSocket();
                try
                {
                    await _webSocket.ConnectAsync(new Uri($"ws://127.0.0.1:{serverPort}"), _shutdown.Token);
                    CrashReporter.LogBreadcrumb("websocket.connected", serverPort);
                    SetListenReady(true);
                    message.SetLength(0);
                    while (_webSocket.State == WebSocketState.Open && !_shutdown.IsCancellationRequested)
                    {
                        WebSocketReceiveResult result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), _shutdown.Token);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;

                        message.Write(buffer, 0, result.Count);
                        if (message.Length > MaxWsMessageBytes)
                        {
                            CrashReporter.Info($"Mensagem WS descartada ({message.Length} bytes).");
                            message.SetLength(0);
                            continue;
                        }
                        if (!result.EndOfMessage)
                            continue;

                        string json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                        message.SetLength(0);
                        UpdateUI(json);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (!_shuttingDown) CrashReporter.Log(ex, "ConnectWebSocket");
                }
                SetListenReady(false);
                if (_shutdown.IsCancellationRequested) break;
                try { await Task.Delay(2000, _shutdown.Token); }
                catch (OperationCanceledException) { break; }
            }
        }

        private void HoldAutoForCurrentTrack()
        {
            string artist = (LblArtistName.Text ?? "").Trim();
            string song = (LblSongTitle.Text ?? "").Trim();
            _autoHoldKey = $"{artist}|{song}".ToLowerInvariant();
            _autoHoldUntilUtc = DateTime.UtcNow.AddSeconds(2);
            CrashReporter.LogBreadcrumb("auto.hold", _autoHoldKey);
        }

        private void ReleaseAutoHold()
        {
            _autoHoldKey = null;
            _autoHoldUntilUtc = DateTime.MinValue;
        }

        private bool ShouldSuppressAutoStatus(string status, string artist, string song)
        {
            bool cooldown = DateTime.UtcNow < _autoHoldUntilUtc;
            bool held = !string.IsNullOrEmpty(_autoHoldKey);
            if (!cooldown && !held) return false;
            if (status == "IDLE") return false;

            if (status is "LISTENING" or "SEARCHING")
                return cooldown || held;

            string key = $"{artist.Trim()}|{song.Trim()}".ToLowerInvariant();
            if (held && key == _autoHoldKey)
                return true;

            ReleaseAutoHold();
            return false;
        }

        private void UpdateUI(string jsonMessage)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonMessage);
                JsonElement root = doc.RootElement;
                string status = root.GetProperty("status").GetString() ?? "IDLE";
                string currentLyrics = root.TryGetProperty("current_lyrics", out var clp) ? clp.GetString() ?? "" : "";
                bool isTranslating = root.TryGetProperty("is_translating", out var tp) && tp.GetBoolean();
                string translationError = root.TryGetProperty("translation_error", out var te) && te.ValueKind == JsonValueKind.String ? te.GetString() ?? "" : "";
                bool autoMode = root.TryGetProperty("auto_mode", out var amp) && amp.GetBoolean();
                string currentLyricsRomanized = root.TryGetProperty("current_lyrics_romanized", out var clr) ? clr.GetString() ?? "" : "";
                string currentLyricsOriginal = root.TryGetProperty("current_lyrics_original", out var clo) ? clo.GetString() ?? "" : "";
                bool isTranslatedActive = root.TryGetProperty("is_translated_active", out var ita) && ita.GetBoolean();
                bool japanesePackMissing = root.TryGetProperty("japanese_pack_missing", out var jp)
                    && jp.ValueKind == JsonValueKind.True;
                string currentLanguage = root.TryGetProperty("current_language", out var cl) ? cl.GetString() ?? "original" : "original";
                string song = root.TryGetProperty("song", out var songEl) ? songEl.GetString() ?? "" : "";
                string artist = root.TryGetProperty("artist", out var artEl) ? artEl.GetString() ?? "" : "";
                int lyricIndex = root.TryGetProperty("current_lyric_index", out var li) && li.TryGetInt32(out int parsedIndex)
                    ? parsedIndex : -1;
                string previousLyrics = root.TryGetProperty("previous_lyrics", out var prevEl) ? prevEl.GetString() ?? "" : "";
                string nextLyrics = root.TryGetProperty("next_lyrics", out var nextEl) ? nextEl.GetString() ?? "" : "";
                string? coverUrl = root.TryGetProperty("cover_art", out var c) ? c.GetString() : null;
                bool festivalMode = root.TryGetProperty("festival_mode", out var fme) && fme.ValueKind == JsonValueKind.True;
                bool playerClock = root.TryGetProperty("player_clock", out var pcl) && pcl.ValueKind == JsonValueKind.True;
                bool manualClockAvailable = root.TryGetProperty("manual_clock_available", out var mca) && mca.ValueKind == JsonValueKind.True;
                bool manualClockOverride = root.TryGetProperty("manual_clock_override", out var mco) && mco.ValueKind == JsonValueKind.True;
                string lyricsServiceStatus = root.TryGetProperty("lyrics_service_status", out var lss) ? lss.GetString() ?? "ok" : "ok";
                string lookupNotice = root.TryGetProperty("lyrics_lookup_notice", out var ln) && ln.ValueKind == JsonValueKind.String ? ln.GetString() ?? "" : "";
                string? festivalAdvanceSong = null;
                string? festivalAdvanceArtist = null;
                if (root.TryGetProperty("festival_advance", out var fa) && fa.ValueKind == JsonValueKind.Object)
                {
                    festivalAdvanceSong = fa.TryGetProperty("song", out var fas) ? fas.GetString() : "";
                    festivalAdvanceArtist = fa.TryGetProperty("artist", out var faa) ? faa.GetString() : "";
                }
                string? fullLyricsRaw = null;
                if (root.TryGetProperty("full_lyrics", out var full) && full.ValueKind is JsonValueKind.Array or JsonValueKind.String)
                    fullLyricsRaw = full.GetRawText();

                if (_shuttingDown || Dispatcher.HasShutdownStarted) return;

                Dispatcher.Invoke(() => {
                    if (ShouldSuppressAutoStatus(status, artist, song))
                    {
                        CrashReporter.LogBreadcrumb("auto.suppress", status);
                        status = "IDLE";
                        currentLyrics = previousLyrics = nextLyrics = "";
                        song = "";
                        coverUrl = "";
                        fullLyricsRaw = null;
                    }

                    UpdateLyricsWaitHint(status, artist, song, festivalMode);
                    currentAppStatus = status;
                    UpdateJapanesePackNotice(status == "SYNCED" && japanesePackMissing, artist, song);
                    // A catalog miss belongs in the lyrics area, never in the service banner.
                    // Global service health may reflect another request (e.g. an earlier 503).
                    // On the home menu, use the failure reason of THIS lookup if available.
                    string serviceNotice = status == "NOT_FOUND" ? "ok"
                        : status == "IDLE" && !string.IsNullOrEmpty(lookupNotice) ? lookupNotice
                        : lyricsServiceStatus;
                    ApplyLyricsServiceStatus(serviceNotice);
                    _playerClock = playerClock;
                    _manualClockAvailable = manualClockAvailable;
                    _manualClockOverride = manualClockOverride;

                    ApplyAutoModeFromServer(autoMode);

                    UpdateTranslationSourceNotice(
                        status == "SYNCED" && root.TryGetProperty("translation_source_notice", out var sourceNotice)
                            ? sourceNotice : default);
                    UpdateSettingsTranslation(status, currentLanguage, isTranslating, translationError, artist, song,
                        !string.IsNullOrWhiteSpace(currentLyrics) || (fullLyricsRaw != null && fullLyricsRaw != "[]"));

                    if (status == "IDLE")
                    {
                        LblSongTitle.Visibility = Visibility.Collapsed;
                        LblArtistName.Text = string.Empty;
                        LblArtistName.Visibility = Visibility.Collapsed;
                        currentCoverUrl = ""; LoadCoverArt("");
                        HomeControls.Visibility = (festivalMode || IsFestivalHubOpen) ? Visibility.Collapsed : Visibility.Visible;
                        isGhostMode = false;
                        LblCurrent.Text = ""; LblPrevious.Text = ""; LblNext.Text = "";
                        _visibleLyrics = null;
                        _currentLyricIndex = -1;
                        RefreshLyricDisplay();
                        LblCurrentOriginal.Text = ""; LblCurrentOriginal.Visibility = Visibility.Collapsed;
                        lastCurrentLyricsOriginal = lastCurrentLyricsRomanized = ""; lastIsTranslatedActive = false;
                        if (_lastFullLyricsJson != null)
                        {
                            _lastFullLyricsJson = null;
                            FullLyricsList.ItemsSource = null;
                            if (LyricsReadingPanel != null) LyricsReadingPanel.Children.Clear();
                            _readingLines.Clear();
                            _readingHighlighted = -1;
                        }
                        LoadingSpinner.Visibility = Visibility.Collapsed;
                        StopLoadingSpinnerAnimation();
                    }
                    else
                    {
                        LblSongTitle.Visibility = Visibility.Visible;
                        HomeControls.Visibility = Visibility.Collapsed;
                        LblSongTitle.Text = song;
                        LblArtistName.Text = artist;
                        LblArtistName.Visibility = string.IsNullOrWhiteSpace(artist)
                            ? Visibility.Collapsed : Visibility.Visible;
                        string incomingCover = coverUrl ?? "";
                        if (incomingCover != currentCoverUrl)
                        {
                            currentCoverUrl = incomingCover;
                            LoadCoverArt(incomingCover);
                        }
                    }

                    if (status == "NOT_FOUND")
                    {
                        currentLyrics = festivalMode ? uiStrings[currentAppLanguage]["FestivalNoLyrics"]
                            : currentAppLanguage switch
                            {
                                "pt" => "Letra não encontrada.",
                                "es" => "Letra no encontrada.",
                                "id" => "Lirik tidak ditemukan.",
                                _ => "Lyrics not found."
                            };
                        previousLyrics = "";
                        nextLyrics = "";
                    }

                    if (status == "LISTENING" || status == "SEARCHING")
                    {
                        LoadingSpinner.Visibility = Visibility.Visible;
                        StartLoadingSpinnerAnimation();
                        LblLoadingText.Text = (status == "LISTENING") ? uiStrings[currentAppLanguage]["Listening"] : uiStrings[currentAppLanguage]["Searching"];
                        LyricsNormalView.Visibility = Visibility.Collapsed;
                    }
                    else if (status != "IDLE")
                    {
                        LoadingSpinner.Visibility = Visibility.Collapsed;
                        StopLoadingSpinnerAnimation();
                        if (!isManualSyncMode) LyricsNormalView.Visibility = Visibility.Visible;
                        LblCurrent.Text = currentLyrics;
                        LblPrevious.Text = previousLyrics;
                        LblNext.Text = nextLyrics;
                        _currentLyricIndex = lyricIndex;
                        RefreshLyricDisplay();
                        lastCurrentLyricsOriginal = currentLyricsOriginal;
                        lastCurrentLyricsRomanized = currentLyricsRomanized;
                        lastIsTranslatedActive = isTranslatedActive;
                        RefreshOriginalLyricsDisplay();
                    }
                    if (fullLyricsRaw != null && fullLyricsRaw != _lastFullLyricsJson)
                    {
                        _lastFullLyricsJson = fullLyricsRaw;
                        _visibleLyrics = JsonSerializer.Deserialize<List<LyricLine>>(fullLyricsRaw);
                        FullLyricsList.ItemsSource = _visibleLyrics;
                        RebuildReadingLines();
                        RefreshLyricDisplay();
                    }

                    RefreshLyricDisplay();
                    ApplyFestivalFromServer(festivalMode, artist, song, status, festivalAdvanceSong, festivalAdvanceArtist);
                    SyncTimingTools();

                    if (!isResizing) UpdateVisualState(isGhostMode);
                });
            }
            catch (OutOfMemoryException ex)
            {
                CrashReporter.Log(ex, "UpdateUI.OOM");
                CrashReporter.TryRecoverMemory();
                try
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        AlbumCoverImg.Source = null;
                        FullLyricsList.ItemsSource = null;
                        _lastFullLyricsJson = null;
                    });
                }
                catch { }
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "UpdateUI");
            }
        }

        private void LoadSkipIcons()
        {
            try
            {
                var prev = LoadSkipIcon("double_arrow_left");
                var next = LoadSkipIcon("double_arrow_right");
                ApplySkipGlyph(ImgPrevTrack, prev);
                ApplySkipGlyph(ImgNextTrack, next);
                ApplySkipGlyph(ImgFestivalPrevTrack, prev);
                ApplySkipGlyph(ImgFestivalNextTrack, next);
                ApplySkipGlyph(ImgOverlayBack, LoadSkipIcon("arrow_back"));
                ApplySkipGlyph(ImgFestivalLineUp, LoadSkipIcon("text_up"));
                ApplySkipGlyph(ImgFestivalLineDown, LoadSkipIcon("text_down"));
                ApplySkipGlyph(IcoListenBig, LoadSkipIcon("icon_listen"));
                ApplySkipGlyph(IcoSearchBig, LoadSkipIcon("icon_search"));
                ApplySkipGlyph(IcoFestivalBig, LoadSkipIcon("icon_festival"));
                ApplySkipGlyph(IcoHelpHome, LoadSkipIcon("icon_help"));
                ApplySkipGlyph(IcoListenSide, LoadSkipIcon("icon_listen"));
                ApplySkipGlyph(IcoSearchSide, LoadSkipIcon("icon_search"));
                ApplySkipGlyph(IcoFestivalSearch, LoadSkipIcon("icon_search"));

                BtnDonate.Tag = LoadSkipIcon("bmc-logo");
                BtnRate.Tag = LoadSkipIcon("rate");
                BtnFeedback.Tag = LoadSkipIcon("feedback");

                _icoLock = LoadSkipIcon("lock");
                _icoLockOpen = LoadSkipIcon("lock_open");
                ApplySkipGlyph(ImgLockIcon, isLocked ? _icoLock : _icoLockOpen);
            }
            catch (Exception ex) { CrashReporter.Log(ex, "LoadSkipIcons"); }
        }

        private static void ApplySkipGlyph(System.Windows.Shapes.Rectangle target, ImageSource? source)
        {
            if (source == null)
            {
                target.OpacityMask = null;
                target.Fill = Brushes.Transparent;
                return;
            }
            var mask = new ImageBrush(source) { Stretch = Stretch.Uniform };
            if (mask.CanFreeze) mask.Freeze();
            target.OpacityMask = mask;
            target.Fill = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0));
        }

        private static ImageSource? LoadSkipIcon(string stem)
        {
            foreach (string name in new[] { stem + ".png", stem + ".svg" })
            {
                string? disk = FindAssetFile(name);
                if (disk == null) continue;
                ImageSource? src = LoadSkipFile(disk);
                if (src != null) return src;
            }

            foreach (string name in new[] { stem + ".png", stem + ".svg" })
            {
                ImageSource? packed = TryLoadPackedSkip(name);
                if (packed != null) return packed;
            }

            CrashReporter.Info($"Ícone de skip ausente: {stem}.png / {stem}.svg");
            return null;
        }

        private static ImageSource? LoadSkipFile(string path)
        {
            try
            {
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                    return DecodeBitmap(new Uri(path, UriKind.Absolute), SkipIconDecodeWidth);

                Color fill = Color.FromRgb(0xE0, 0xE0, 0xE0);
                return SvgGlyph.TryLoadFile(path, fill);
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "LoadSkipFile");
                return null;
            }
        }

        private static ImageSource? TryLoadPackedSkip(string fileName)
        {
            foreach (string uri in new[]
            {
                $"pack://application:,,,/assets/{fileName}",
                $"pack://siteoforigin:,,,/assets/{fileName}",
            })
            {
                try
                {
                    if (fileName.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                    {
                        var info = Application.GetResourceStream(new Uri(uri, UriKind.Absolute));
                        if (info?.Stream == null) continue;
                        using var reader = new StreamReader(info.Stream);
                        return SvgGlyph.TryParse(reader.ReadToEnd(), Color.FromRgb(0xE0, 0xE0, 0xE0));
                    }
                    return DecodeBitmap(new Uri(uri, UriKind.Absolute), SkipIconDecodeWidth);
                }
                catch { }
            }
            return null;
        }

        private static string? FindAssetFile(string fileName)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in AssetSearchDirs())
            {
                string path = System.IO.Path.Combine(dir, fileName);
                if (seen.Add(path) && File.Exists(path))
                    return path;
            }
            return null;
        }

        private static IEnumerable<string> AssetSearchDirs()
        {
            string? dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 7 && !string.IsNullOrEmpty(dir); i++)
            {
                yield return System.IO.Path.Combine(dir, "assets");
                yield return System.IO.Path.Combine(dir, "Frontline", "assets");
                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        private void StartLoadingSpinnerAnimation()
        {
            if (_spinnerAnimating) return;
            _spinnerAnimating = true;
            AnimateSpinnerRotationStep();
            AnimateSpinnerArcStep();
        }

        private void StopLoadingSpinnerAnimation()
        {
            _spinnerAnimating = false;
            ListenArcSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            ListenArc.BeginAnimation(Ellipse.StrokeDashOffsetProperty, null);
            ListenArc.BeginAnimation(UIElement.OpacityProperty, null);
            ListenArcSpin.Angle = 0;
            ListenArc.StrokeDashOffset = 39;
            ListenArc.Opacity = 1.0;
        }

        private void AnimateSpinnerRotationStep()
        {
            if (!_spinnerAnimating) return;

            double durationSeconds = 0.5 + _spinnerRandom.NextDouble() * 1.7;
            double fromAngle = ListenArcSpin.Angle;
            double toAngle = fromAngle + 360.0;

            var rotationAnim = new DoubleAnimation
            {
                From = fromAngle,
                To = toAngle,
                Duration = TimeSpan.FromSeconds(durationSeconds),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };

            rotationAnim.Completed += (s, e) =>
            {
                if (!_spinnerAnimating) return;
                ListenArcSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                ListenArcSpin.Angle = toAngle % 360.0;
                AnimateSpinnerRotationStep();
            };

            ListenArcSpin.BeginAnimation(RotateTransform.AngleProperty, rotationAnim);
        }

        private void AnimateSpinnerArcStep()
        {
            if (!_spinnerAnimating) return;

            double targetOffset = _spinnerRandom.NextDouble() * 39.0;
            double durationSeconds = 0.35 + _spinnerRandom.NextDouble() * 0.9;

            var arcAnim = new DoubleAnimation
            {
                To = targetOffset,
                Duration = TimeSpan.FromSeconds(durationSeconds),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };

            double targetOpacity = 0.35 + _spinnerRandom.NextDouble() * 0.65;
            double opacityDuration = 0.3 + _spinnerRandom.NextDouble() * 0.8;
            var opacityAnim = new DoubleAnimation
            {
                To = targetOpacity,
                Duration = TimeSpan.FromSeconds(opacityDuration),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };

            arcAnim.Completed += (s, e) =>
            {
                if (!_spinnerAnimating) return;
                AnimateSpinnerArcStep();
            };

            ListenArc.BeginAnimation(Ellipse.StrokeDashOffsetProperty, arcAnim);
            ListenArc.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        }

        private void LoadCoverArt(string? url)
        {
            try
            {
                if (string.IsNullOrEmpty(url))
                {
                    ApplyMenuLogo(force: true);
                    return;
                }

                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && url.Length > 400_000)
                {
                    CrashReporter.Info("Capa data-URI ignorada (grande demais).");
                    return;
                }

                AlbumCoverImg.Source = DecodeBitmap(new Uri(url, UriKind.Absolute));
                SetLogoAdornShown(false);
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "LoadCoverArt");
                currentCoverUrl = "";
            }
        }

        private static BitmapImage DecodeBitmap(Uri uri, int? decodePixelWidth = CoverDecodeWidth)
        {
            BitmapImage bitmap = new();
            bitmap.BeginInit();
            bitmap.UriSource = uri;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
            if (decodePixelWidth is > 0)
                bitmap.DecodePixelWidth = decodePixelWidth.Value;
            bitmap.EndInit();
            if (bitmap.CanFreeze) bitmap.Freeze();
            return bitmap;
        }

        private async void SendCommand(string action, string? lang = null, string? artist = null, string? song = null, double? time = null, bool? autoOn = null, Dictionary<string, object?>? extra = null)
        {
            try
            {
                if (_webSocket != null && _webSocket.State == WebSocketState.Open)
                {
                    var p = new Dictionary<string, object?> { ["action"] = action };
                    if (lang != null) p["lang"] = lang;
                    if (artist != null) p["artist"] = artist;
                    if (song != null) p["song"] = song;
                    if (time != null) p["time"] = time;
                    if (autoOn != null) p["on"] = autoOn.Value;
                    if (action == "RESET") p["hold_auto"] = true;
                    if (extra != null)
                    {
                        foreach (var kv in extra)
                            p[kv.Key] = kv.Value;
                    }
                    await _webSocket.SendAsync(
                        new ArraySegment<byte>(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(p))),
                        WebSocketMessageType.Text, true, _shutdown.Token);
                }
            }
            catch (Exception ex) { CrashReporter.Log(ex, "SendCommand"); }
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (this.WindowState == WindowState.Maximized) BtnRestore.Visibility = Visibility.Visible;
            else if (this.WindowState == WindowState.Normal) BtnRestore.Visibility = Visibility.Collapsed;
        }

        private void BtnRestore_Click(object sender, RoutedEventArgs e) { this.WindowState = WindowState.Normal; }
        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (!isGhostMode) DragMove(); }
        private void ResizeGrip_DragDelta(object sender, DragDeltaEventArgs e) { Width = Math.Max(MinWidth, Width + e.HorizontalChange); Height = Math.Max(MinHeight, Height + e.VerticalChange); }
        private void BtnMinimize_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }

        private void BtnExit_Click(object sender, RoutedEventArgs e)
        {
            SendCommand("QUIT");
            ShutdownEngine();
            Application.Current.Shutdown();
        }

        private void BtnSearchShow_Click(object sender, RoutedEventArgs e)
        {
            OpenManualSearchScreen();
        }

        private void OpenManualSearchScreen()
        {
            try
            {
                BtnMenu.IsChecked = false;
                if (!_festivalModeActive)
                    FestivalHubPanel.Visibility = Visibility.Collapsed;
                SearchInputPanel.Visibility = Visibility.Visible;
                SetOverlayBackVisible(true);
                ResizeGrip.Visibility = Visibility.Visible;
                TopRightControls.Visibility = Visibility.Visible;
                RefreshHistoryEmptyState();
                if (!isResizing) UpdateVisualState(false);
                Dispatcher.BeginInvoke(() =>
                {
                    try { TxtArtist.Focus(); } catch { }
                });
            }
            catch (Exception ex) { CrashReporter.Log(ex, "OpenManualSearchScreen"); }
        }

        private void TurnAutoOff()
        {
            _wantAuto = false;
            BtnAutoSide.IsChecked = false;
            AppSettings.SetBool("AutoMode", false);
            if (_autoSyncedWithServer)
                SendCommand("AUTO_SET", autoOn: false);
        }

        private void TxtSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
                BtnManualSearch_Execute(sender, e);
        }

        private void BtnManualSearch_Execute(object sender, RoutedEventArgs e)
        {
            string artist = SearchHistoryStore.Clamp(TxtArtist.Text);
            string song = SearchHistoryStore.Clamp(TxtSong.Text);
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(song))
                return;
            TxtArtist.Text = artist;
            TxtSong.Text = song;
            RememberSearch(artist, song);
            RememberFestivalSearch(artist, song);
            if (!_festivalModeActive)
            {
                TurnAutoOff();
                ReleaseAutoHold();
            }
            SendCommand("MANUAL_SEARCH", null, artist, song);
            SearchInputPanel.Visibility = Visibility.Collapsed;
            SetOverlayBackVisible(IsFestivalHubOpen);
        }

        private void BtnSearchCancel_Click(object sender, RoutedEventArgs e)
        {
            SearchInputPanel.Visibility = Visibility.Collapsed;
            SearchHistoryList.SelectedItem = null;
            SetOverlayBackVisible(IsFestivalHubOpen);
            if (!isResizing) UpdateVisualState(isGhostMode);
        }
        private void BtnManualClockSide_Click(object sender, RoutedEventArgs e)
        {
            if (!_manualClockAvailable)
            {
                BtnManualClockSide.IsChecked = false;
                return;
            }
            SendCommand("MANUAL_CLOCK_SET", autoOn: BtnManualClockSide.IsChecked == true);
        }
        private void FullLyricsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FullLyricsList.SelectedItem is not LyricLine s) return;
            SendCommand("SET_SYNC_TIME", null, null, null, s.Timestamp);
            isManualSyncMode = false;
            OnFestivalLinePicked();
            FullLyricsList.Visibility = Visibility.Collapsed;
            LyricsNormalView.Visibility = Visibility.Visible;
            FullLyricsList.SelectedItem = null;
            RefreshLyricDisplay();
        }
        private void BtnListen_Click(object sender, RoutedEventArgs e)
        {
            if (!_listenReady || _webSocket?.State != WebSocketState.Open) return;
            ReleaseAutoHold();
            SendCommand("LISTEN");
        }
        private void SendMediaKey(byte virtualKey)
        {
            keybd_event(virtualKey, 0, 0, UIntPtr.Zero);
            keybd_event(virtualKey, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        private void BtnPrevTrack_Click(object sender, RoutedEventArgs e) { SendMediaKey(VK_MEDIA_PREV_TRACK); }
        private void BtnNextTrack_Click(object sender, RoutedEventArgs e) { SendMediaKey(VK_MEDIA_NEXT_TRACK); }
        private void BtnAuto_Click(object sender, RoutedEventArgs e)
        {
            ReleaseAutoHold();
            _wantAuto = BtnAutoSide.IsChecked == true;
            AppSettings.SetBool("AutoMode", _wantAuto);
            if (_autoSyncedWithServer)
                SendCommand("AUTO_TOGGLE");
            SyncTimingTools();
        }
        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            HoldAutoForCurrentTrack();
            SendCommand("RESET");
            BtnMenu.IsChecked = false;
        }
        private void BtnTrans_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton button || button.Tag is not string mode) return;
            string previous = _settingsPreferredTranslation;
            _settingsBaseLyricsMode = mode;
            UpdateTranslationMode(previous);
        }

        private void BtnTranslateTarget_Click(object sender, RoutedEventArgs e)
        {
            string previous = _settingsPreferredTranslation;
            _settingsTranslationEnabled = BtnTranslateTarget.IsChecked == true;
            UpdateTranslationMode(previous);
        }

        private void TranslationTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingTranslationTarget ||
                !(CmbTranslationTarget.IsDropDownOpen || CmbTranslationTarget.IsKeyboardFocusWithin) ||
                CmbTranslationTarget.SelectedItem is not ComboBoxItem item || item.Tag is not string target ||
                target == _settingsTranslationTarget) return;
            string previous = _settingsPreferredTranslation;
            _settingsTranslationTarget = target;
            UpdateTranslationMode(previous);
        }

        private void UpdateTranslationMode(string previous)
        {
            string mode = _settingsPreferredTranslation;
            AppSettings.SetString("BaseLyricsMode", _settingsBaseLyricsMode);
            AppSettings.SetBool("LyricsTranslationEnabled", _settingsTranslationEnabled);
            AppSettings.SetString("LyricsTranslationTarget", _settingsTranslationTarget);
            AppSettings.SetString("PreferredTranslation", mode);
            if (previous != mode)
            {
                _settingsTranslationFailed = false;
                _settingsTranslationKey = "";
                _settingsPendingTranslation = null;
                if (currentAppStatus == "SYNCED")
                    RequestSettingsTranslation(LblArtistName.Text, LblSongTitle.Text);
            }
            SyncSettingsTranslation();
            RefreshOriginalLyricsDisplay();
        }

        private void ChkKeepOriginal_Click(object sender, RoutedEventArgs e)
        {
            keepOriginalWithTranslation = ChkKeepOriginal.IsChecked == true;
            AppSettings.SetBool("KeepOriginalWithTranslation", keepOriginalWithTranslation);
            RefreshOriginalLyricsDisplay();
        }

        private void RefreshOriginalLyricsDisplay()
        {
            string secondary = _settingsBaseLyricsMode == "romanized" && !string.IsNullOrWhiteSpace(lastCurrentLyricsRomanized)
                ? lastCurrentLyricsRomanized : lastCurrentLyricsOriginal;
            bool show = _settingsTranslationEnabled && keepOriginalWithTranslation && lastIsTranslatedActive &&
                        _settingsCurrentTranslation is not ("original" or "romanized") && !string.IsNullOrWhiteSpace(secondary);
            LblCurrentOriginal.Text = secondary;
            LblCurrentOriginal.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        private void BtnStartHelp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(HelpWebsiteUrl) { UseShellExecute = true });
                WindowState = WindowState.Minimized;
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "HelpWebsite");
                AlertDark("Não foi possível abrir o link: " + ex.Message);
            }
        }
        private void BtnDonate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://www.buymeacoffee.com/juliocax") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "Donate");
                AlertDark("Não foi possível abrir o link: " + ex.Message);
            }
        }

        private void BtnStoreUpdate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(StoreProductUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "OpenStoreUpdate");
                AlertDark(uiStrings[currentAppLanguage]["StoreUpdateOpenError"]);
            }
        }

        private void BtnRate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(StoreReviewUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "RateApp");
                AlertDark("Não foi possível abrir o link: " + ex.Message);
            }
        }

        private void BtnFeedback_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(FeedbackFormUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "Feedback");
                AlertDark("Não foi possível abrir o link: " + ex.Message);
            }
        }

        private void ShowNewVersionNotesIfNeeded()
        {
            string version = ReleaseNotesWindow.CurrentVersion;
            if (AppSettings.GetString("LastSeenReleaseNotesVersion", "") == version) return;
            ShowReleaseNotes();
        }

        private void ShowReleaseNotes()
        {
            try
            {
                if (SettingsPopup != null) SettingsPopup.IsOpen = false;
                var notes = new ReleaseNotesWindow(currentAppLanguage) { Owner = this };
                notes.ShowDialog();
                AppSettings.SetString("LastSeenReleaseNotesVersion", ReleaseNotesWindow.CurrentVersion);
            }
            catch (Exception ex) { CrashReporter.Log(ex, "ReleaseNotes"); }
        }

        private void BtnReleaseNotes_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(ReleaseNotesWindow.FullReleaseUrl ?? HelpWebsiteUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CrashReporter.Log(ex, "ReleaseNotes");
                AlertDark("Não foi possível abrir o link: " + ex.Message);
            }
        }

        private void InitSearchHistory()
        {
            try
            {
                _searchHistory.Clear();
                foreach (var row in SearchHistoryStore.Load())
                    _searchHistory.Add(row);
                SearchHistoryList.ItemsSource = _searchHistory;
                _historyView = CollectionViewSource.GetDefaultView(_searchHistory);
                StyleSearchHistoryRows();
                ApplyHistorySort();
                RefreshHistoryDateLabels();
                RefreshHistoryEmptyState();
            }
            catch (Exception ex) { CrashReporter.Log(ex, "InitSearchHistory"); }
        }

        private void StyleSearchHistoryRows()
        {
            if (SearchHistoryList == null) return;
            var text = new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE4));
            text.Freeze();
            SearchHistoryList.Resources[SystemColors.HighlightBrushKey] = Brushes.Transparent;
            SearchHistoryList.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = Brushes.Transparent;
            SearchHistoryList.Resources[SystemColors.ControlBrushKey] = Brushes.Transparent;
            SearchHistoryList.Resources[SystemColors.HighlightTextBrushKey] = text;
            SearchHistoryList.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = text;
        }

        private void RememberSearch(string artist, string song)
        {
            try
            {
                string key = $"{artist}|{song}".ToLowerInvariant();
                var existing = _searchHistory.FirstOrDefault(r => r.Key == key);
                if (existing != null)
                    _searchHistory.Remove(existing);
                var row = new SearchHistoryEntry
                {
                    Artist = artist,
                    Song = song,
                    SearchedAtUtc = DateTime.UtcNow,
                };
                row.Normalize();
                row.RefreshDateLabel(currentAppLanguage);
                _searchHistory.Insert(0, row);
                while (_searchHistory.Count > SearchHistoryStore.MaxEntries)
                    _searchHistory.RemoveAt(_searchHistory.Count - 1);
                PersistSearchHistory();
                ApplyHistorySort();
                RefreshHistoryEmptyState();
            }
            catch (Exception ex) { CrashReporter.Log(ex, "RememberSearch"); }
        }

        private void PersistSearchHistory() => SearchHistoryStore.Save(_searchHistory);

        private void RefreshHistoryEmptyState()
        {
            if (LblSearchHistoryEmpty == null) return;
            LblSearchHistoryEmpty.Visibility = _searchHistory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshHistoryDateLabels()
        {
            foreach (var row in _searchHistory)
                row.RefreshDateLabel(currentAppLanguage);
            _historyView?.Refresh();
        }

        private void RefreshHistoryHeaders()
        {
            if (!uiStrings.TryGetValue(currentAppLanguage, out var t)) return;
            if (ColHistoryArtist != null)
                ColHistoryArtist.Header = HeaderWithArrow(t["HistoryArtist"], "Artist");
            if (ColHistorySong != null)
                ColHistorySong.Header = HeaderWithArrow(t["HistorySong"], "Song");
            if (ColHistoryDate != null)
                ColHistoryDate.Header = HeaderWithArrow(t["HistoryDate"], "Date");
        }

        private string HeaderWithArrow(string title, string column)
        {
            if (_historySort != column) return title;
            return _historyDir == ListSortDirection.Ascending ? title + " ▲" : title + " ▼";
        }

        private void ApplyHistorySort()
        {
            if (_historyView == null) return;
            string prop = _historySort switch
            {
                "Artist" => nameof(SearchHistoryEntry.Artist),
                "Song" => nameof(SearchHistoryEntry.Song),
                _ => nameof(SearchHistoryEntry.SearchedAtUtc),
            };
            _historyView.SortDescriptions.Clear();
            _historyView.SortDescriptions.Add(new SortDescription(prop, _historyDir));
            RefreshHistoryHeaders();
        }

        private void HistoryHeader_Click(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not GridViewColumnHeader header) return;
            if (header.Role == GridViewColumnHeaderRole.Padding) return;
            if (header.Column == null || header.Column == ColHistoryDelete) return;
            string column = header.Column == ColHistoryArtist ? "Artist"
                          : header.Column == ColHistorySong ? "Song"
                          : "Date";
            if (_historySort == column)
                _historyDir = _historyDir == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
            else
            {
                _historySort = column;
                _historyDir = column == "Date" ? ListSortDirection.Descending : ListSortDirection.Ascending;
            }
            ApplyHistorySort();
        }

        private void HistoryList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (FindParentButton(e.OriginalSource as DependencyObject) != null)
                return;
            var item = FindParentListViewItem(e.OriginalSource as DependencyObject);
            if (item?.DataContext is SearchHistoryEntry row)
                RunHistorySearch(row);
        }

        private static ListViewItem? FindParentListViewItem(DependencyObject? node)
        {
            while (node != null)
            {
                if (node is ListViewItem item) return item;
                node = VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        private void RunHistorySearch(SearchHistoryEntry row)
        {
            TxtArtist.Text = row.Artist;
            TxtSong.Text = row.Song;
            BtnManualSearch_Execute(this, new RoutedEventArgs());
        }

        private void BtnHistoryDelete_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not FrameworkElement fe || fe.DataContext is not SearchHistoryEntry row)
                return;
            _searchHistory.Remove(row);
            PersistSearchHistory();
            RefreshHistoryEmptyState();
        }

        private static Button? FindParentButton(DependencyObject? node)
        {
            while (node != null)
            {
                if (node is Button b) return b;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        private void ApplyAutoModeFromServer(bool autoMode)
        {
            if (!_autoSyncedWithServer)
            {
                _autoSyncedWithServer = true;
                BtnAutoSide.IsChecked = _wantAuto;
                if (_wantAuto != autoMode)
                    SendCommand("AUTO_TOGGLE");
                return;
            }

            BtnAutoSide.IsChecked = autoMode;
            if (_wantAuto != autoMode)
            {
                _wantAuto = autoMode;
                AppSettings.SetBool("AutoMode", _wantAuto);
            }
        }

        private void RestoreFontAndAuto()
        {
            _loadingSettings = true;
            try
            {
                double font = AppSettings.GetDouble("FontSize", 26);
                if (SldFontSize != null)
                    SldFontSize.Value = Math.Clamp(font, SldFontSize.Minimum, SldFontSize.Maximum);
                _lyricLineCount = (int)AppSettings.GetDouble("LyricLineCount", 3);
                if (_lyricLineCount is not (0 or 1 or 3 or 5)) _lyricLineCount = 3;
                if (CmbLyricLines != null)
                    foreach (ComboBoxItem item in CmbLyricLines.Items)
                        if (item.Tag?.ToString() == _lyricLineCount.ToString())
                            CmbLyricLines.SelectedItem = item;
                _lyricAlignment = AppSettings.GetString("LyricAlignment", "center");
                if (_lyricAlignment is not ("left" or "center" or "right")) _lyricAlignment = "center";
                if (CmbLyricAlignment != null)
                    foreach (ComboBoxItem item in CmbLyricAlignment.Items)
                        if (item.Tag?.ToString() == _lyricAlignment)
                            CmbLyricAlignment.SelectedItem = item;
                RefreshLyricDisplay();
                _wantAuto = AppSettings.GetBool("AutoMode", false);
                if (BtnAutoSide != null)
                    BtnAutoSide.IsChecked = _wantAuto;
                string translation = AppSettings.GetString("PreferredTranslation", "original");
                bool ValidTarget(string code) => TranslationTargets.Any(target => target.Code == code)
                    || InstalledOfflineTargets().Any(target => target.Code == code);
                _settingsBaseLyricsMode = AppSettings.GetString("BaseLyricsMode", translation) == "romanized" ? "romanized" : "original";
                string destination = AppSettings.GetString("LyricsTranslationTarget", ValidTarget(translation) ? translation : "en");
                _settingsTranslationTarget = ValidTarget(destination) ? destination : "en";
                _settingsTranslationEnabled = AppSettings.GetBool("LyricsTranslationEnabled", ValidTarget(translation));
                keepOriginalWithTranslation = AppSettings.GetBool("KeepOriginalWithTranslation", false);
                ChkKeepOriginal.IsChecked = keepOriginalWithTranslation;
                string lang = AppSettings.GetString("AppLanguage", "en");
                if (!uiStrings.ContainsKey(lang)) lang = "en";
                currentAppLanguage = lang;
                _showThemeBehindLyrics = AppSettings.GetBool("ShowThemeBehindLyrics", true);
                ChkThemeBehindLyrics.IsChecked = _showThemeBehindLyrics;
                double opacity = AppSettings.GetDouble("BgOpacity", 1.0);
                if (SldBgOpacity != null)
                    SldBgOpacity.Value = Math.Clamp(opacity, SldBgOpacity.Minimum, SldBgOpacity.Maximum);
                else
                    bgOpacity = Math.Clamp(opacity, 0.0, 1.0);

                isLocked = AppSettings.GetBool("OverlayLocked", false);
                BtnLockOverlay.IsChecked = isLocked;
                lockHotKeyVk = (uint)AppSettings.GetDouble("LockHotkeyVk", 0);
                lockHotkeyModifiers = (uint)AppSettings.GetDouble("LockHotkeyMods", 0);
                UpdateShortcutButtonText();

            }
            catch (Exception ex) { CrashReporter.Log(ex, "RestoreFontAndAuto"); }
            finally { _loadingSettings = false; }
        }

        private void RestoreWindowPlacement()
        {
            // Restores only if the rectangle still fits inside the virtual area
            // (the monitor may have been disconnected). Contribution by Warith Adetayo.
            try
            {
                double w = AppSettings.GetDouble("WindowWidth", double.NaN);
                double h = AppSettings.GetDouble("WindowHeight", double.NaN);
                double x = AppSettings.GetDouble("WindowLeft", double.NaN);
                double y = AppSettings.GetDouble("WindowTop", double.NaN);

                if (!double.IsNaN(w) && w >= MinWidth && w <= SystemParameters.VirtualScreenWidth)
                    Width = w;
                if (!double.IsNaN(h) && h >= MinHeight && h <= SystemParameters.VirtualScreenHeight)
                    Height = h;

                if (double.IsNaN(x) || double.IsNaN(y)) return;

                bool visivel = x + Width >= SystemParameters.VirtualScreenLeft + 60
                            && x <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 60
                            && y + Height >= SystemParameters.VirtualScreenTop + 20
                            && y <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 20;
                if (!visivel) return;

                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = x;
                Top = y;
            }
            catch (Exception ex) { CrashReporter.Log(ex, "RestoreWindowPlacement"); }
        }

        private void ScheduleSave()
        {
            if (_loadingSettings || !IsLoaded) return;
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        internal bool ConfirmDark(string title, string message)
        {
            var t = uiStrings[currentAppLanguage];
            return ShowDarkDialog(title, message, t["ConfirmAction"], t["ConfirmCancel"], showCancel: true);
        }

        internal void AlertDark(string message)
        {
            var t = uiStrings.TryGetValue(currentAppLanguage, out var dict) ? dict : uiStrings["en"];
            ShowDarkDialog("", message, t["ConfirmOk"], "", showCancel: false);
        }

        private bool ShowDarkDialog(string title, string message, string yesText, string noText, bool showCancel)
        {
            if (DarkDialogOverlay == null)
                return MessageBox.Show(message, title, showCancel ? MessageBoxButton.YesNo : MessageBoxButton.OK) == MessageBoxResult.Yes;

            LblDarkDialogTitle.Text = title ?? "";
            LblDarkDialogTitle.Visibility = string.IsNullOrWhiteSpace(title) ? Visibility.Collapsed : Visibility.Visible;
            LblDarkDialogBody.Text = message ?? "";
            BtnDarkDialogYes.Content = yesText;
            BtnDarkDialogNo.Content = noText;
            BtnDarkDialogNo.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
            _darkDialogResult = false;
            DarkDialogOverlay.Visibility = Visibility.Visible;
            DarkDialogOverlay.Focus();
            _darkDialogFrame = new DispatcherFrame();
            Dispatcher.PushFrame(_darkDialogFrame);
            _darkDialogFrame = null;
            DarkDialogOverlay.Visibility = Visibility.Collapsed;
            return _darkDialogResult;
        }

        private void CloseDarkDialog(bool result)
        {
            _darkDialogResult = result;
            if (_darkDialogFrame != null)
                _darkDialogFrame.Continue = false;
        }

        private void BtnDarkDialogYes_Click(object sender, RoutedEventArgs e) => CloseDarkDialog(true);
        private void BtnDarkDialogNo_Click(object sender, RoutedEventArgs e) => CloseDarkDialog(false);

        private void DarkDialogOverlay_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseDarkDialog(false);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                CloseDarkDialog(true);
                e.Handled = true;
            }
        }

        private void PersistSettings()
        {
            if (_loadingSettings) return;
            try
            {
                if (SldFontSize != null)
                    AppSettings.SetDouble("FontSize", SldFontSize.Value);
                AppSettings.SetDouble("BgOpacity", SldBgOpacity != null ? SldBgOpacity.Value : bgOpacity);
                AppSettings.SetBool("ShowThemeBehindLyrics", _showThemeBehindLyrics);
                AppSettings.SetDouble("LyricLineCount", _lyricLineCount);
                AppSettings.SetString("LyricAlignment", _lyricAlignment);
                AppSettings.SetBool("AutoMode", _wantAuto);
                AppSettings.SetString("AppLanguage", currentAppLanguage);
                PersistAppearance();

                if (WindowState != WindowState.Normal) return;

                AppSettings.SetDouble("WindowLeft", Left);
                AppSettings.SetDouble("WindowTop", Top);
                AppSettings.SetDouble("WindowWidth", _preAddonsSize?.Width ?? Width);
                AppSettings.SetDouble("WindowHeight", _preAddonsSize?.Height ?? Height);
                AppSettings.SetBool("OverlayLocked", isLocked);
                AppSettings.SetDouble("LockHotkeyVk", lockHotKeyVk);
                AppSettings.SetDouble("LockHotkeyMods", lockHotkeyModifiers);
            }
            catch (Exception ex) { CrashReporter.Log(ex, "PersistSettings"); }
        }
    }

    public class LyricLine
    {
        [JsonPropertyName("timestamp")] public double Timestamp { get; set; }
        [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// Amarra processos filhos ao ciclo de vida do overlay: se o overlay morrer
    /// (Stop do Visual Studio, crash, Gerenciador de Tarefas), o Windows mata o filho.
    /// </summary>
    internal static class ChildProcessJob
    {
        private static readonly IntPtr _job = Create();

        private static IntPtr Create()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE

            int size = Marshal.SizeOf(info);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ptr, (uint)size);
            }
            finally { Marshal.FreeHGlobal(ptr); }
            return job;
        }

        /// Chame logo depois de Process.Start() do servidor Python.
        public static void Attach(Process p)
        {
            try { AssignProcessToJobObject(_job, p.Handle); }
            catch (Exception ex) { CrashReporter.Log(ex, "ChildProcessJob.Attach"); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attrs, string? name);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);

        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
    }

}
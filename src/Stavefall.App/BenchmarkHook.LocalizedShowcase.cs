#if STAVEFALL_BENCHMARK_HOOK
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Models;
using Windows.Storage.Streams;
using Windows.UI;

namespace Stavefall.App;

internal static partial class BenchmarkHook
{
    private const string DemoConnectedDeviceName = "Digital Piano (MIDI)";

    private static readonly string? StoreScreenshotsLanguages = Normalize(Environment.GetEnvironmentVariable("STAVEFALL_STORE_SCREENSHOTS_LANGUAGES"));

    private sealed record LocalizedSlideSpec(
        string OutputFile,
        string SourceFile,
        bool IsDark,
        string Headline,
        string Subhead);

    private sealed record LanguageShowcaseSpec(
        string Tag,
        bool IsRtl,
        string BannerFontFamily,
        LocalizedSlideSpec[] Slides);

    private static readonly LanguageShowcaseSpec[] AllLocalizedShowcases =
    [
        new LanguageShowcaseSpec(
            "en-US",
            IsRtl: false,
            BannerFontFamily: "Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "Learn piano at your own pace",
                    "Sheet music and falling notes stay in sync — Wait mode pauses until you play the right keys."),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "Play out of the box with Built-in Piano audio",
                    "Real-time grading and sustain dynamics with USB MIDI, Bluetooth MIDI, or your computer keyboard."),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "Grand-staff sheet music with live feedback",
                    "Crisp Bravura engraving, smooth barline scrolling, and instant note-by-note highlights."),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 graded pieces, plus MIDI & MusicXML import",
                    "Search and sort your library instantly, drag and drop files, and customize hand parts."),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "MusicXML scores with 1–5 fingerings",
                    "Open .mid, .midi, .musicxml, and .mxl files straight from File Explorer — 100% offline."),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "Focus on the exact bars that need work",
                    "Spot mistake hotspots after every run and drill tough passages with Loop this bar and Speed Trainer."),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "Track progress locally — 100% offline & private",
                    "No account, no subscription, no ads. Export CSV history or back up your library in one click."),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "Smart Auto Fingering for your hand size",
                    "Generate 1–5 fingerings offline with PianoPlayer on both sheet music and falling notes.")
            ]),
        new LanguageShowcaseSpec(
            "zh-CN",
            IsRtl: false,
            BannerFontFamily: "Microsoft YaHei UI, Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "按自己的节奏轻松学钢琴",
                    "大谱表五线谱与瀑布流实时同步，等待模式会在按下正确琴键前自动暂停。"),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "内置钢琴音色，开箱即弹",
                    "支持 USB MIDI、蓝牙 MIDI 或电脑键盘，提供实时评分与细腻延音动态。"),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "精排大谱表五线谱，实时逐音反馈",
                    "清晰的 Bravura 乐谱排版、跨小节平滑滚动与即时命中高亮提示。"),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 首分级曲目，支持导入 MIDI 与 MusicXML",
                    "即时搜索与多维度排序曲库，拖放导入乐谱文件并自由分配左右手声部。"),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "支持 MusicXML 乐谱与 1–5 指法显示",
                    "直接从资源管理器打开 .mid、.midi、.musicxml 和 .mxl 文件，全程 100% 离线。"),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "精准锁定难点小节，高效反复攻克",
                    "每次练习后定位错音热点，使用“循环此小节”与提速训练专注突破瓶颈。"),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "本地追踪练习进度，100% 离线私密",
                    "无账号、无订阅、无广告。支持导出 CSV 历史记录或一键备份恢复整个曲库。"),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "贴合手型的智能自动指法",
                    "由 PianoPlayer 驱动，100% 离线为五线谱与瀑布流一键生成 1–5 钢琴指法。")
            ]),
        new LanguageShowcaseSpec(
            "ja-JP",
            IsRtl: false,
            BannerFontFamily: "Yu Gothic UI, Meiryo UI, Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "自分のペースでピアノを上達",
                    "大譜表の楽譜とフォーリングノーツが同期 — 待機モードが正しい鍵盤を待ちます。"),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "内蔵ピアノ音源ですぐに演奏",
                    "USB MIDI・Bluetooth MIDI・PC キーボードに対応し、リアルタイム判定とペダル表現を実現。"),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "リアルタイム判定付きの大譜表楽譜",
                    "美しい Bravura 記譜、滑らかな小節スクロール、ひと音ごとの即時ハイライト表示。"),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 曲のレベル別練習曲と MIDI・MusicXML 対応",
                    "曲ライブラリを即座に検索・並べ替え。ドラッグ＆ドロップや左右パート設定も自在。"),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "1–5 の運指番号付き MusicXML 楽譜に対応",
                    "エクスプローラーから .mid・.midi・.musicxml・.mxl を直接開けます — 完全オフライン。"),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "苦手な小節だけをピンポイントで反復練習",
                    "練習後にミスの多い小節を可視化し、「この小節をループ」とスピードトレーナーで克服。"),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "上達をローカルで記録 — 完全オフライン＆安心",
                    "アカウント・サブスク・広告なし。CSV 出力やライブラリ丸ごとのバックアップもワンクリック。"),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "手のサイズに合わせた自動運指生成",
                    "PianoPlayer 搭載 — 完全オフラインで楽譜とフォーリングノーツに 1–5 の運指を自動配置。")
            ]),
        new LanguageShowcaseSpec(
            "ko-KR",
            IsRtl: false,
            BannerFontFamily: "Malgun Gothic, Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "나만의 속도로 배우는 피아노",
                    "큰보표 악보와 폴링 노트가 실시간 동기화 — 대기 모드가 올바른 건반을 기다립니다."),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "내장 피아노 사운드로 설치 즉시 연주",
                    "USB MIDI, 블루투스 MIDI, 컴퓨터 키보드로 실시간 채점과 서스테인 다이내믹을 경험하세요."),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "실시간 피드백을 제공하는 큰보표 악보",
                    "선명한 Bravura 악보, 부드러운 마디 스크롤, 음표별 즉각적인 적중 하이라이트."),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48개 단계별 연습곡과 MIDI·MusicXML 가져오기",
                    "곡 라이브러리를 즉시 검색·정렬하고, 드래그 앤 드롭과 오른손·왼손 트랙 설정을 지원합니다."),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "1–5 손가락 번호가 표시되는 MusicXML 악보",
                    "파일 탐색기에서 .mid, .midi, .musicxml, .mxl 파일을 바로 여세요 — 100% 오프라인."),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "연습이 필요한 마디만 정확하게 집중 훈련",
                    "매 연주 후 실수 집중 마디를 확인하고 '이 마디 반복'과 속도 트레이너로 빠르게 정복하세요."),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "100% 오프라인 로컬 진도 관리와 완벽한 개인정보 보호",
                    "계정·구독·광고 없음. CSV 기록 내보내기와 원클릭 라이브러리 백업·복원을 지원합니다."),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "내 손 크기에 맞춘 스마트 자동 운지",
                    "PianoPlayer 기반으로 악보와 폴링 노트에 1–5 손가락 번호를 100% 오프라인 자동 생성합니다.")
            ]),
        new LanguageShowcaseSpec(
            "es-ES",
            IsRtl: false,
            BannerFontFamily: "Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "Aprende piano a tu propio ritmo",
                    "Partitura y notas descendentes en sincronía: el modo de espera aguarda tus teclas."),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "Toca desde el primer segundo con piano integrado",
                    "Evaluación en vivo y pedal de sustain con MIDI USB, Bluetooth MIDI o teclado de PC."),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "Partitura en gran pentagrama con respuesta en vivo",
                    "Notación Bravura nítida, desplazamiento fluido entre compases y aciertos al instante."),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 piezas graduadas e importación MIDI y MusicXML",
                    "Busca y ordena tu biblioteca al instante, arrastra archivos y asigna cada mano."),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "Partituras MusicXML con digitación 1–5",
                    "Abre archivos .mid, .midi, .musicxml y .mxl directo desde el Explorador — 100 % sin conexión."),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "Concéntrate justo en los compases que más cuestan",
                    "Detecta los focos de error tras cada sesión y practícalos con «Repetir este compás» y Entrenador de velocidad."),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "Sigue tu progreso en local — 100 % sin conexión y privado",
                    "Sin cuenta, sin suscripción, sin anuncios. Exporta tu historial en CSV o haz una copia en un clic."),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "Digitación automática adaptada a tu mano",
                    "Genera digitaciones 1–5 sin conexión con PianoPlayer en partitura y notas descendentes.")
            ]),
        new LanguageShowcaseSpec(
            "fr-FR",
            IsRtl: false,
            BannerFontFamily: "Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "Apprenez le piano à votre rythme",
                    "Partition et notes défilantes synchronisées — le mode Attente patiente jusqu'aux bonnes touches."),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "Jouez immédiatement avec le piano intégré",
                    "Évaluation en direct et pédale forte en USB MIDI, Bluetooth MIDI ou au clavier d'ordinateur."),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "Partition sur double portée avec retour en direct",
                    "Gravure Bravura précise, défilement fluide des mesures et surbrillance note par note."),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 morceaux progressifs + import MIDI et MusicXML",
                    "Recherchez et triez votre bibliothèque en un éclair, glissez-déposez vos fichiers et réglez les mains."),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "Partitions MusicXML avec doigtés 1–5",
                    "Ouvrez vos fichiers .mid, .midi, .musicxml et .mxl depuis l'Explorateur — 100 % hors ligne."),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "Ciblez précisément les mesures à retravailler",
                    "Repérez vos erreurs après chaque séance et enchaînez avec « Boucler cette mesure » et Progression de tempo."),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "Suivez vos progrès en local — 100 % hors ligne et privé",
                    "Sans compte, sans abonnement, sans pub. Exportez en CSV ou sauvegardez votre bibliothèque en un clic."),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "Doigtés automatiques adaptés à votre main",
                    "Générez des doigtés 1–5 hors ligne avec PianoPlayer sur la partition et les notes défilantes.")
            ]),
        new LanguageShowcaseSpec(
            "de-DE",
            IsRtl: false,
            BannerFontFamily: "Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "Klavier lernen in Ihrem eigenen Tempo",
                    "Notenblatt und fallende Noten bleiben synchron — der Wartemodus wartet auf die richtigen Tasten."),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "Sofort losspielen mit integriertem Klavierklang",
                    "Live-Bewertung und Haltepedal mit USB-MIDI, Bluetooth-MIDI oder Ihrer PC-Tastatur."),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "Klavier-Notenblatt mit direktem Live-Feedback",
                    "Gestochen scharfer Bravura-Notensatz, ruhiges Takt-Scrollen und sofortige Treffer-Markierungen."),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 abgestufte Stücke + MIDI- & MusicXML-Import",
                    "Bibliothek sofort durchsuchen und sortieren, Dateien per Drag-and-drop laden und Hände zuweisen."),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "MusicXML-Partituren mit 1–5 Fingersätzen",
                    "Öffnen Sie .mid-, .midi-, .musicxml- und .mxl-Dateien direkt im Explorer — 100 % offline."),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "Genau die Takte üben, die noch Arbeit brauchen",
                    "Fehler-Hotspots sofort erkennen und gezielt mit „Diesen Takt wiederholen“ und Tempo-Trainer meistern."),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "Fortschritt lokal verfolgen — 100 % offline & privat",
                    "Kein Konto, kein Abo, keine Werbung. CSV-Export oder komplettes Bibliothek-Backup mit einem Klick."),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "Smarter Auto-Fingersatz für Ihre Handgröße",
                    "Erzeugt 1–5 Fingersätze offline mit PianoPlayer auf Notenblatt und fallenden Noten.")
            ]),
        new LanguageShowcaseSpec(
            "ar-SA",
            IsRtl: true,
            BannerFontFamily: "Segoe UI",
            Slides:
            [
                new(
                    "01-split-view-wait-mode.png",
                    "03-wait-mode.png",
                    IsDark: false,
                    "تعلّم البيانو بالسرعة التي تناسبك",
                    "النوتة الموسيقية والنوتات المتساقطة متزامنتان — يتوقف وضع الانتظار حتى تعزف المفاتيح الصحيحة."),
                new(
                    "02-falling-notes-built-in-audio.png",
                    "02-falling-notes.png",
                    IsDark: true,
                    "اعزف فوراً بصوت البيانو المدمج",
                    "تقييم فوري وديناميكية دواسة الاستدامة مع USB MIDI أو بلوتوث MIDI أو لوحة مفاتيح الحاسوب."),
                new(
                    "03-sheet-music-live-feedback.png",
                    "04-sheet-music.png",
                    IsDark: false,
                    "نوتة موسيقية على المدرّج الكبير بتقييم فوري",
                    "تدوين Bravura واضح وتمرير سلس بين الموازير وتظليل لحظي لكل نوتة."),
                new(
                    "04-song-library-search-sort.png",
                    "01-library.png",
                    IsDark: false,
                    "48 مقطوعة متدرجة مع استيراد MIDI وMusicXML",
                    "ابحث في مكتبتك وافرزها فوراً، واسحب الملفات وأفلتها وخصّص مسارات اليدين."),
                new(
                    "05-musicxml-fingerings.png",
                    "18-musicxml-fingering.png",
                    IsDark: false,
                    "نوتات MusicXML مع ترقيم الأصابع 1–5",
                    "افتح ملفات \u200E.mid و \u200E.midi و \u200E.musicxml و \u200E.mxl مباشرة من مستكشف الملفات — بدون إنترنت 100%."),
                new(
                    "06-smart-practice-drills.png",
                    "11-post-run-summary.png",
                    IsDark: false,
                    "ركّز على الموازير التي تحتاج إلى تدريب بدقة",
                    "اكتشف مواطن الأخطاء بعد كل جلسة وتدرّب عليها باستخدام «تكرار هذا المازور» ومدرّب السرعة."),
                new(
                    "07-progress-and-privacy.png",
                    "05-progress.png",
                    IsDark: false,
                    "تابع تقدمك محلياً — بدون إنترنت 100% وبخصوصية تامة",
                    "بلا حساب أو اشتراك أو إعلانات. صدّر سجل CSV أو انسخ مكتبتك احتياطياً بنقرة واحدة."),
                new(
                    "08-auto-fingering.png",
                    "26-auto-fingering.png",
                    IsDark: false,
                    "ترقيم أصابع تلقائي يناسب مقاس يدك",
                    "أنشئ أرقام الأصابع 1–5 بدون إنترنت عبر PianoPlayer على النوتة الموسيقية والنوتات المتساقطة.")
            ])
    ];

    private static async Task RunLocalizedStoreShowcaseScenarioAsync(MainWindow window)
    {
        string screenshotsRoot = !string.IsNullOrWhiteSpace(StoreScreenshotsDir)
            ? StoreScreenshotsDir
            : throw new InvalidOperationException("STAVEFALL_STORE_SCREENSHOTS_DIR must be set for localized_store_showcase scenario.");

        Directory.CreateDirectory(screenshotsRoot);
        string rawRoot = Path.Combine(screenshotsRoot, "localized");
        string showcaseRoot = Path.Combine(screenshotsRoot, "store-showcase");
        Directory.CreateDirectory(rawRoot);
        Directory.CreateDirectory(showcaseRoot);

        if (window.Content is not Grid captureHost)
        {
            throw new InvalidOperationException("MainWindow.Content is not a Grid.");
        }

        await ResizeClientDipsAsync(window, captureHost, 1280, 720);

        MainViewModel vm = window.ViewModel;
        LibrarySongItemViewModel libraryDisplaySong =
            vm.Library.Songs.FirstOrDefault()
            ?? throw new InvalidOperationException("No songs available in Library for localized_store_showcase scenario.");
        LibrarySongItemViewModel practiceSong =
            vm.Library.Songs.FirstOrDefault(static s => s.Entry.Title.Contains("Minuet", StringComparison.OrdinalIgnoreCase))
            ?? vm.Library.Songs.FirstOrDefault(static s => s.Entry.Title.Contains("Ode to Joy", StringComparison.OrdinalIgnoreCase))
            ?? libraryDisplaySong;
        LibrarySongItemViewModel musicXmlSong =
            vm.Library.Songs.FirstOrDefault(static s => s.Entry.FileName.EndsWith(".musicxml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("No .musicxml song found in Library for localized_store_showcase scenario.");

        FrameworkElement layoutRoot = captureHost.FindName("RootLayoutGrid") as FrameworkElement ?? captureHost;
        var navView = captureHost.FindName("RootNavView") as NavigationView
            ?? throw new InvalidOperationException("RootNavView not found.");

        bool useDemoBadge = !vm.IsMidiInputConnected;
        LanguageShowcaseSpec[] selectedSpecs = SelectRequestedLanguages();

        int rawCapturedCount = 0;
        int slideComposedCount = 0;

        foreach (LanguageShowcaseSpec lang in selectedSpecs)
        {
            await SwitchLanguageAsync(window, vm, layoutRoot, lang.Tag, lang.IsRtl, useDemoBadge);
            navView.IsPaneOpen = false;

            string rawLangDir = Path.Combine(rawRoot, lang.Tag);
            string showcaseLangDir = Path.Combine(showcaseRoot, lang.Tag);
            Directory.CreateDirectory(rawLangDir);
            Directory.CreateDirectory(showcaseLangDir);

            async Task CaptureRawAsync(string fileName, bool isDark)
            {
                await CaptureRootPngAsync(captureHost, isDark, Path.Combine(rawLangDir, fileName), 1920, 1080);
                rawCapturedCount++;
            }

            // 1. Library (Light)
            await SetThemeAsync(window, captureHost, isDark: false);
            vm.NavigateToLibraryCommand.Execute(null);
            vm.Library.SelectedSong = libraryDisplaySong;
            await WaitRenderFramesAsync(window, 4, 220);
            await CaptureRawAsync("01-library.png", isDark: false);

            // 2. Falling Notes mid-song (Dark)
            await SetThemeAsync(window, captureHost, isDark: true);
            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.FallingNotes);
            vm.Engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
            vm.Practice.CountInEnabled = false;
            vm.Practice.ShowNoteNames = true;
            await vm.Library.PracticeSongAsync(practiceSong);
            vm.Practice.DismissAutoFingeringTip();
            await WaitRenderFramesAsync(window, 3, 150);
            int[] heldFallingKeys = await PrepareLiveMidSongPerformanceAsync(window, vm, chordsToPlay: 8);
            try
            {
                await CaptureRawAsync("02-falling-notes.png", isDark: true);
            }
            finally
            {
                ReleaseHeldVirtualKeys(vm, heldFallingKeys);
                if (vm.Practice.IsPlaying)
                {
                    vm.Practice.Stop();
                }
            }

            // 3. Split View in Wait Mode (Light)
            await SetThemeAsync(window, captureHost, isDark: false);
            await PrepareWaitModeWaitingChordAsync(window, vm);
            await CaptureRawAsync("03-wait-mode.png", isDark: false);
            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }

            // 4. Sheet Music mid-song with live feedback (Light)
            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SheetMusic);
            await WaitForQuantizedScoreAsync(vm);
            int[] heldSheetKeys = await PrepareLiveMidSongPerformanceAsync(window, vm, chordsToPlay: 8);
            try
            {
                window.PulseRenderLoop();
                await WaitRenderFramesAsync(window, 3, 200);
                await CaptureRawAsync("04-sheet-music.png", isDark: false);
            }
            finally
            {
                ReleaseHeldVirtualKeys(vm, heldSheetKeys);
                if (vm.Practice.IsPlaying)
                {
                    vm.Practice.Stop();
                }
            }

            // 5. Post-Run Summary overlay (Light)
            vm.PostRunSummary.LoadResult(BuildSampleSummaryResult(practiceSong));
            vm.IsPostRunSummaryOpen = true;
            await WaitRenderFramesAsync(window, 4, 240);
            await CaptureRawAsync("11-post-run-summary.png", isDark: false);
            vm.DismissPostRunSummary();
            await WaitRenderFramesAsync(window, 2, 100);

            // 6. Progress view (Light)
            vm.NavigateToLibraryCommand.Execute(null);
            vm.NavigateToProgressCommand.Execute(null);
            await WaitRenderFramesAsync(window, 4, 240);
            await CaptureRawAsync("05-progress.png", isDark: false);

            // 7. MusicXML 1–5 fingerings on grand staff (Light)
            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SheetMusic);
            vm.Practice.SelectedMode = PracticeMode.PlayAlong;
            await vm.Library.PracticeSongAsync(musicXmlSong);
            await WaitForQuantizedScoreAsync(vm);
            vm.Practice.SeekToMs(0.0);
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 4, 240);
            await CaptureRawAsync("18-musicxml-fingering.png", isDark: false);

            // 8. Auto Fingering in Split View with 1–5 fingerings on Sheet Music + Falling Notes (Light)
            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
            vm.Practice.SelectedMode = PracticeMode.PlayAlong;
            vm.Practice.CountInEnabled = false;
            vm.Practice.ShowNoteNames = true;
            vm.Practice.ShowFingerings = true;
            await vm.Library.PracticeSongAsync(practiceSong);
            vm.Practice.DismissAutoFingeringTip();
            await WaitForQuantizedScoreAsync(vm);
            await vm.Practice.QuickAutoFingeringAsync();
            if (!vm.Practice.HasActiveFingerings)
            {
                throw new InvalidOperationException($"QuickAutoFingeringAsync did not populate fingerings for '{lang.Tag}' 26-auto-fingering.png.");
            }
            await WaitForQuantizedScoreAsync(vm);
            vm.Practice.SeekToMs(0.0);
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 5, 250);
            await CaptureRawAsync("26-auto-fingering.png", isDark: false);
            await vm.Practice.ClearFingeringsAsync();
            vm.Practice.DismissFingeringInfoBar();
            await WaitRenderFramesAsync(window, 2, 100);

            // Compose all 8 framed 1920x1080 Store Showcase slides using native DirectWrite banners.
            foreach (LocalizedSlideSpec slide in lang.Slides)
            {
                using SKBitmap bannerBitmap = await RenderDirectWriteBannerAsync(
                    window,
                    captureHost,
                    lang,
                    slide.Headline,
                    slide.Subhead,
                    slide.IsDark);

                string sourcePath = Path.Combine(rawLangDir, slide.SourceFile);
                string slidePath = Path.Combine(showcaseLangDir, slide.OutputFile);
                ComposeShowcaseSlide(sourcePath, bannerBitmap, slide.IsDark, slidePath);
                slideComposedCount++;

                if (string.Equals(lang.Tag, "en-US", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(slidePath, Path.Combine(showcaseRoot, slide.OutputFile), overwrite: true);
                }
            }
        }

        // Restore English before closing.
        await SwitchLanguageAsync(window, vm, layoutRoot, "en-US", isRtl: false, useDemoBadge);

        WriteTelemetry(w =>
        {
            w.WriteString("scenario", "localized_store_showcase");
            w.WriteNumber("language_count", selectedSpecs.Length);
            w.WriteNumber("raw_captured_count", rawCapturedCount);
            w.WriteNumber("slide_composed_count", slideComposedCount);
        }, swallowErrors: true);
    }

    private static LanguageShowcaseSpec[] SelectRequestedLanguages()
    {
        if (string.IsNullOrWhiteSpace(StoreScreenshotsLanguages))
        {
            return AllLocalizedShowcases;
        }

        var requested = new HashSet<string>(
            StoreScreenshotsLanguages.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        LanguageShowcaseSpec[] filtered = AllLocalizedShowcases
            .Where(s => requested.Contains(s.Tag))
            .ToArray();

        if (filtered.Length == 0)
        {
            throw new InvalidOperationException(
                $"STAVEFALL_STORE_SCREENSHOTS_LANGUAGES='{StoreScreenshotsLanguages}' matched no supported showcase languages.");
        }

        return filtered;
    }

    private static async Task SwitchLanguageAsync(
        MainWindow window,
        MainViewModel vm,
        FrameworkElement layoutRoot,
        string langTag,
        bool isRtl,
        bool useDemoBadge)
    {
        LanguageOption option = vm.Settings.LanguageOptions.FirstOrDefault(
            o => string.Equals(o.Tag, langTag, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Language option '{langTag}' was not found in Settings.LanguageOptions.");

        FlowDirection expectedFlow = isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        vm.Settings.SelectedLanguage = option;

        for (int i = 0; i < 10; i++)
        {
            bool tagMatched = string.Equals(LocalizationService.Instance.CurrentLanguageTag, langTag, StringComparison.OrdinalIgnoreCase);
            bool flowMatched = LocalizationService.Instance.CurrentFlowDirection == expectedFlow
                && layoutRoot.FlowDirection == expectedFlow;
            if (tagMatched && flowMatched)
            {
                break;
            }
            await WaitRenderFramesAsync(window, 2, 100);
        }

        if (!string.Equals(LocalizationService.Instance.CurrentLanguageTag, langTag, StringComparison.OrdinalIgnoreCase)
            || LocalizationService.Instance.CurrentFlowDirection != expectedFlow
            || layoutRoot.FlowDirection != expectedFlow)
        {
            throw new InvalidOperationException(
                $"Failed to switch UI language to '{langTag}' (expectedFlow={expectedFlow}, actualFlow={layoutRoot.FlowDirection}, currentTag='{LocalizationService.Instance.CurrentLanguageTag}').");
        }

        if (useDemoBadge)
        {
            vm.IsMidiInputConnected = true;
            vm.IsPortBusy = false;
            string badge = LocalizationService.Format("ConnectedFormat", DemoConnectedDeviceName);
            vm.InputBadgeText = badge;
            vm.InputBadgeToolTip = badge;
        }

        await WaitRenderFramesAsync(window, 4, 220);
    }

    private static async Task<SKBitmap> RenderDirectWriteBannerAsync(
        MainWindow window,
        Grid captureHost,
        LanguageShowcaseSpec lang,
        string headline,
        string subhead,
        bool isDark)
    {
        const int bannerDipW = 1280;
        const int bannerDipH = 124;
        const int bannerPxW = 1920;
        const int bannerPxH = 186;

        Color headlineColor = isDark
            ? Color.FromArgb(255, 0xF8, 0xFA, 0xFC)
            : Color.FromArgb(255, 0x0F, 0x17, 0x2A);
        Color subheadColor = isDark
            ? Color.FromArgb(255, 0xCB, 0xD5, 0xE1)
            : Color.FromArgb(255, 0x47, 0x55, 0x69);

        var fontFamily = new FontFamily(lang.BannerFontFamily);
        FlowDirection flow = lang.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

        var headlineBlock = new TextBlock
        {
            Text = headline,
            FontFamily = fontFamily,
            FontSize = 29.33,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(headlineColor),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            IsTextScaleFactorEnabled = false,
            FlowDirection = flow,
            Language = lang.Tag
        };

        var subheadBlock = new TextBlock
        {
            Text = subhead,
            FontFamily = fontFamily,
            FontSize = 15.33,
            FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush(subheadColor),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            IsTextScaleFactorEnabled = false,
            FlowDirection = flow,
            Language = lang.Tag
        };

        var headlineBox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 1160,
            Child = headlineBlock
        };

        var subheadBox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 1160,
            Child = subheadBlock
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(60, 4, 60, 0),
            Spacing = 6,
            FlowDirection = flow,
            Language = lang.Tag
        };
        stack.Children.Add(headlineBox);
        stack.Children.Add(subheadBox);

        // Keep the captured root FlowDirection=LeftToRight (WinUI 3 RenderTargetBitmap mirrors/clips roots whose own
        // FlowDirection is RightToLeft) and anchor both opposite corners so the captured visual bounds stay exactly 1280x124 DIPs.
        var anchorBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        var topLeftAnchor = new Border
        {
            Width = 1,
            Height = 1,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = anchorBrush
        };
        var bottomRightAnchor = new Border
        {
            Width = 1,
            Height = 1,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = anchorBrush
        };

        var bannerGrid = new Grid
        {
            Width = bannerDipW,
            Height = bannerDipH,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = null,
            IsHitTestVisible = false,
            FlowDirection = FlowDirection.LeftToRight,
            Language = lang.Tag
        };
        bannerGrid.Children.Add(topLeftAnchor);
        bannerGrid.Children.Add(bottomRightAnchor);
        bannerGrid.Children.Add(stack);

        captureHost.Children.Add(bannerGrid);
        try
        {
            bannerGrid.UpdateLayout();
            await WaitRenderFramesAsync(window, 2, 40);

            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(bannerGrid, bannerPxW, bannerPxH);
            IBuffer pixelBuffer = await rtb.GetPixelsAsync();
            byte[] bgra = pixelBuffer.ToArray();
            int pxW = rtb.PixelWidth;
            int pxH = rtb.PixelHeight;
            if (pxW <= 0 || pxH <= 0 || bgra.Length < pxW * pxH * 4)
            {
                throw new InvalidOperationException(
                    $"DirectWrite banner RenderTargetBitmap produced empty output ({pxW}x{pxH}) for '{lang.Tag}'.");
            }

            // Clear the 4x4 corner pixels occupied by the 1x1 DIP bounds anchors so alpha is strictly 0 there.
            int cornerSpan = Math.Min(4, Math.Min(pxW, pxH));
            for (int y = 0; y < cornerSpan; y++)
            {
                for (int x = 0; x < cornerSpan; x++)
                {
                    int tl = ((y * pxW) + x) * 4;
                    bgra[tl] = 0;
                    bgra[tl + 1] = 0;
                    bgra[tl + 2] = 0;
                    bgra[tl + 3] = 0;

                    int br = (((pxH - 1 - y) * pxW) + (pxW - 1 - x)) * 4;
                    bgra[br] = 0;
                    bgra[br + 1] = 0;
                    bgra[br + 2] = 0;
                    bgra[br + 3] = 0;
                }
            }

            var bitmap = new SKBitmap(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
            Marshal.Copy(bgra, 0, bitmap.GetPixels(), pxW * pxH * 4);
            return bitmap;
        }
        finally
        {
            captureHost.Children.Remove(bannerGrid);
        }
    }

    private static void ComposeShowcaseSlide(
        string sourceScreenshotPath,
        SKBitmap bannerBitmap,
        bool isDark,
        string outputPath)
    {
        const int canvasW = 1920;
        const int canvasH = 1080;
        const float frameW = 1522f;
        const float frameH = 856f;
        const float frameX = (canvasW - frameW) * 0.5f;
        const float frameY = 186f;
        const float cornerRadius = 16f;

        using SKBitmap sourceBitmap = SKBitmap.Decode(sourceScreenshotPath)
            ?? throw new InvalidOperationException($"Failed to decode '{sourceScreenshotPath}' for Store showcase slide.");

        using var surface = SKSurface.Create(new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul));
        SKCanvas canvas = surface.Canvas;

        // Subtle Fluent 2 studio backdrop gradient
        SKColor[] bgColors = isDark
            ? [new SKColor(0x0B, 0x13, 0x24), new SKColor(0x11, 0x1E, 0x35), new SKColor(0x0A, 0x11, 0x1F)]
            : [new SKColor(0xEA, 0xF2, 0xFC), new SKColor(0xF8, 0xFA, 0xFC), new SKColor(0xE8, 0xF0, 0xFB)];
        using (SKShader bgShader = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f),
            new SKPoint(canvasW, canvasH),
            bgColors,
            [0f, 0.5f, 1f],
            SKShaderTileMode.Clamp))
        using (var bgPaint = new SKPaint { Shader = bgShader, IsAntialias = true })
        {
            canvas.DrawRect(0f, 0f, canvasW, canvasH, bgPaint);
        }

        // Soft top-center radial ambient accent glow
        SKColor glowCenter = isDark ? new SKColor(0x25, 0x63, 0xEB, 0x34) : new SKColor(0x00, 0x67, 0xC0, 0x18);
        SKColor glowEdge = isDark ? new SKColor(0x25, 0x63, 0xEB, 0x00) : new SKColor(0x00, 0x67, 0xC0, 0x00);
        using (SKShader glowShader = SKShader.CreateRadialGradient(
            new SKPoint(canvasW * 0.5f, 90f),
            760f,
            [glowCenter, glowEdge],
            [0f, 1f],
            SKShaderTileMode.Clamp))
        using (var glowPaint = new SKPaint { Shader = glowShader, IsAntialias = true })
        {
            canvas.DrawRect(0f, 0f, canvasW, canvasH, glowPaint);
        }

        // Native DirectWrite localized headline + subhead banner
        using (SKImage bannerImg = SKImage.FromBitmap(bannerBitmap))
        {
            canvas.DrawImage(
                bannerImg,
                new SKRect(0f, 0f, canvasW, frameY),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }

        var frameRect = new SKRect(frameX, frameY, frameX + frameW, frameY + frameH);
        using var frameRRect = new SKRoundRect(frameRect, cornerRadius, cornerRadius);

        // Soft realistic drop shadow beneath elevated rounded app window
        SKColor shadowColor = isDark ? new SKColor(0x00, 0x00, 0x00, 0x99) : new SKColor(0x0F, 0x17, 0x2A, 0x30);
        using (SKImageFilter shadowFilter = SKImageFilter.CreateDropShadowOnly(0f, 18f, 26f, 26f, shadowColor))
        using (var shadowPaint = new SKPaint { Color = shadowColor, ImageFilter = shadowFilter, IsAntialias = true })
        {
            canvas.DrawRoundRect(frameRRect, shadowPaint);
        }

        // Crisp rounded app screenshot
        canvas.Save();
        canvas.ClipRoundRect(frameRRect, SKClipOperation.Intersect, antialias: true);
        using (SKImage sourceImg = SKImage.FromBitmap(sourceBitmap))
        {
            canvas.DrawImage(sourceImg, frameRect, new SKSamplingOptions(SKCubicResampler.CatmullRom));
        }
        canvas.Restore();

        // Hairline Fluent 2 frame stroke
        using (var borderPaint = new SKPaint
        {
            Color = isDark ? new SKColor(0xFF, 0xFF, 0xFF, 0x2E) : new SKColor(0x0F, 0x17, 0x2A, 0x24),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f,
            IsAntialias = true
        })
        {
            canvas.DrawRoundRect(frameRRect, borderPaint);
        }

        using SKImage slideImg = surface.Snapshot();
        using SKData encoded = slideImg.Encode(SKEncodedImageFormat.Png, 95);
        using FileStream fs = File.Create(outputPath);
        encoded.SaveTo(fs);
    }
}
#endif

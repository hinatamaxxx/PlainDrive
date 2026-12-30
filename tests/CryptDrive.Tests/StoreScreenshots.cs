#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// PlainDrive's 12-language Microsoft Store screenshots (5 per locale = 60 total; 1920 x 1080, 24-bit opaque RGB PNGs,
/// zero alpha), adapted from CryptDrive's off-screen screenshot foundation.
/// Fast 0 ms no-op unless <c>PLAINDRIVE_STORE_SHOTS</c> (legacy single ja-jp output dir) or
/// <c>PLAINDRIVE_STORE_SHOTS_ROOT</c> (multi-locale root dir, e.g. <c>artifacts\store-assets</c>, optionally filtered by
/// <c>PLAINDRIVE_STORE_SHOTS_LANGS</c>) is set.
/// </summary>
[Collection(LanguageCollection.Name)]
[LegacyArchiveVerification(TestAntiPattern.AP2_MediaGeneratorInTests, "Microsoft Store screenshot generator; opt-in via PLAINDRIVE_STORE_SHOTS.")]
public sealed class StoreScreenshots : IDisposable
{
    private const string FolderVariable = "PLAINDRIVE_STORE_SHOTS";
    private const string RootVariable = "PLAINDRIVE_STORE_SHOTS_ROOT";
    private const string LangsVariable = "PLAINDRIVE_STORE_SHOTS_LANGS";
    private const string ShowcaseVariable = "PLAINDRIVE_STORE_SHOWCASE";
    private const double Scale = 1.3;
    private const int ShowcaseCanvasWidth = 1920;
    private const int ShowcaseCanvasHeight = 1080;
    private const double ShowcaseLeftSafeX = 188;
    private const double ShowcaseRightSafeX = 1732;
    private const double ShowcaseTopSafeY = 52;
    private const double ShowcaseBottomSafeY = 1036;
    private static readonly Regex KanaRegex = new(@"[\u3040-\u30FF]", RegexOptions.Compiled);
    private string? _root;

    internal static readonly string[] ExpectedShowcaseFiles =
    [
        "Showcase-1-direct-upload-explorer-ja.png",
        "Showcase-2-standard-mode-share-ja.png",
        "Showcase-3-multi-account-drives-ja.png",
        "Showcase-4-virtual-usb-drive-ja.png",
        "Showcase-5-one-time-buy-demo-ja.png"
    ];

    internal static readonly string[] ExpectedFiles =
    [
        "Screenshot-1-drives-ja.png",
        "Screenshot-2-explorer-transfer-ja.png",
        "Screenshot-3-drive-settings-ja.png",
        "Screenshot-4-demo-drive-ja.png",
        "Screenshot-5-tray-flyout-ja.png"
    ];

    internal sealed record StoreLocaleSpec(string StoreLocale, string AppLang, string FileSuffix);

    internal static readonly StoreLocaleSpec[] AllLocales =
    [
        new("ja-jp", "ja", "ja"),
        new("en-us", "en", "en"),
        new("zh-cn", "zh-Hans", "zh-cn"),
        new("zh-tw", "zh-Hant", "zh-tw"),
        new("ko-kr", "ko", "ko"),
        new("es-es", "es", "es"),
        new("pt-br", "pt-BR", "pt-br"),
        new("fr-fr", "fr", "fr"),
        new("de-de", "de", "de"),
        new("id-id", "id", "id"),
        new("th-th", "th", "th"),
        new("vi-vn", "vi", "vi"),
    ];

    private sealed record SampleLocale(
        string MyDriveName,
        string WorkDriveName,
        string WorkFolder,
        string PhotosFolder,
        string TaxFolder,
        string PlanUrlFile,
        string BudgetFile,
        string ContractFile,
        string VideoFile,
        string FamilyPhotoFile,
        string WorkDesignFolder,
        string WorkScheduleUrl,
        string WorkDeliveryZip,
        string TransferFolderName,
        string OldDraftFile,
        string ReceiptFile,
        string PlanOldFile,
        string PlanFinalFile,
        string BeachPhotoFile,
        IReadOnlyDictionary<string, string> TypeNames);

    private static SampleLocale SampleFor(string lang) => lang switch
    {
        "en" => new(
            "My Drive", "My Drive (Work)",
            "Work", "Photos", "Tax Return 2026",
            "Project_Plan_2026.url", "Budget 2026.txt", "Contract.zip", "Travel Video.mp4", "Family Photo.jpg",
            "Design Drafts", "Schedule.url", "Deliverables.zip",
            "Trip Photos",
            "Old Draft.txt", "Receipt.png", "Project_Plan.txt", "Project_Plan_Final.txt", "Ocean.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "File folder", [".url"] = "Internet Shortcut", [".xlsx"] = "Microsoft Excel Worksheet",
                [".docx"] = "Microsoft Word Document", [".pdf"] = "PDF File", [".txt"] = "Text Document",
                [".zip"] = "Compressed (zipped) Folder", [".jpg"] = "JPG File", [".png"] = "PNG File", [".mp4"] = "MP4 File"
            }),
        "zh-Hans" => new(
            "我的云端硬盘", "我的云端硬盘 (工作)",
            "工作", "照片", "年度报税 2026",
            "项目计划_2026.url", "家庭账本 2026.txt", "合同资料.zip", "旅行视频.mp4", "家庭合影.jpg",
            "设计方案", "进度表.url", "交付资料.zip",
            "旅行照片",
            "旧草稿.txt", "收据.png", "企划书.txt", "企划书_最终版.txt", "海景.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "文件夹", [".url"] = "Internet 快捷方式", [".xlsx"] = "Microsoft Excel 工作表",
                [".docx"] = "Microsoft Word 文档", [".pdf"] = "PDF 文件", [".txt"] = "文本文档",
                [".zip"] = "压缩(zipped)文件夹", [".jpg"] = "JPG 文件", [".png"] = "PNG 文件", [".mp4"] = "MP4 文件"
            }),
        "zh-Hant" => new(
            "我的雲端硬碟", "我的雲端硬碟 (工作)",
            "工作", "相片", "報稅資料 2026",
            "專案計畫_2026.url", "記帳本 2026.txt", "合約檔案.zip", "旅遊影片.mp4", "家庭合照.jpg",
            "設計提案", "進度表.url", "交付檔案.zip",
            "旅遊相片",
            "舊草稿.txt", "收據.png", "企劃書.txt", "企劃書_最終版.txt", "海邊.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "檔案資料夾", [".url"] = "網際網路捷徑", [".xlsx"] = "Microsoft Excel 工作表",
                [".docx"] = "Microsoft Word 文件", [".pdf"] = "PDF 檔案", [".txt"] = "文字文件",
                [".zip"] = "壓縮的 (zipped) 資料夾", [".jpg"] = "JPG 檔案", [".png"] = "PNG 檔案", [".mp4"] = "MP4 檔案"
            }),
        "ko" => new(
            "내 드라이브", "내 드라이브 (업무용)",
            "업무", "사진", "연말정산 2026",
            "기획서_2026.url", "가계부 2026.txt", "계약서.zip", "여행 동영상.mp4", "가족 사진.jpg",
            "디자인 시안", "일정표.url", "납품 자료.zip",
            "여행 사진",
            "이전 초안.txt", "영수증.png", "기획서.txt", "기획서_최종본.txt", "바다.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "파일 폴더", [".url"] = "인터넷 바로 가기", [".xlsx"] = "Microsoft Excel 워크시트",
                [".docx"] = "Microsoft Word 문서", [".pdf"] = "PDF 파일", [".txt"] = "텍스트 문서",
                [".zip"] = "압축(ZIP) 폴더", [".jpg"] = "JPG 파일", [".png"] = "PNG 파일", [".mp4"] = "MP4 파일"
            }),
        "es" => new(
            "Mi unidad", "Mi unidad (Trabajo)",
            "Trabajo", "Fotos", "Impuestos 2026",
            "Plan_Proyecto_2026.url", "Presupuesto 2026.txt", "Contrato.zip", "Video de viaje.mp4", "Foto familiar.jpg",
            "Propuestas", "Calendario.url", "Entregables.zip",
            "Fotos del viaje",
            "Borrador antiguo.txt", "Recibo.png", "Propuesta.txt", "Propuesta_Final.txt", "Playa.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "Carpeta de archivos", [".url"] = "Acceso directo de Internet", [".xlsx"] = "Hoja de cálculo de Microsoft Excel",
                [".docx"] = "Documento de Microsoft Word", [".pdf"] = "Archivo PDF", [".txt"] = "Documento de texto",
                [".zip"] = "Carpeta comprimida (en zip)", [".jpg"] = "Archivo JPG", [".png"] = "Archivo PNG", [".mp4"] = "Archivo MP4"
            }),
        "pt-BR" => new(
            "Meu Drive", "Meu Drive (Trabalho)",
            "Trabalho", "Fotos", "Imposto 2026",
            "Plano_Projeto_2026.url", "Orçamento 2026.txt", "Contrato.zip", "Vídeo da viagem.mp4", "Foto da família.jpg",
            "Projetos", "Cronograma.url", "Entregas.zip",
            "Fotos da viagem",
            "Rascunho antigo.txt", "Recibo.png", "Proposta.txt", "Proposta_Final.txt", "Praia.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "Pasta de arquivos", [".url"] = "Atalho da Internet", [".xlsx"] = "Planilha do Microsoft Excel",
                [".docx"] = "Documento do Microsoft Word", [".pdf"] = "Arquivo PDF", [".txt"] = "Documento de Texto",
                [".zip"] = "Pasta Compactada", [".jpg"] = "Arquivo JPG", [".png"] = "Arquivo PNG", [".mp4"] = "Arquivo MP4"
            }),
        "fr" => new(
            "Mon Drive", "Mon Drive (Travail)",
            "Travail", "Photos", "Impôts 2026",
            "Plan_Projet_2026.url", "Budget 2026.txt", "Contrat.zip", "Vidéo de voyage.mp4", "Photo de famille.jpg",
            "Maquettes", "Planning.url", "Livrables.zip",
            "Photos de voyage",
            "Ancien brouillon.txt", "Reçu.png", "Proposition.txt", "Proposition_Finale.txt", "Mer.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "Dossier de fichiers", [".url"] = "Raccourci Internet", [".xlsx"] = "Feuille de calcul Microsoft Excel",
                [".docx"] = "Document Microsoft Word", [".pdf"] = "Fichier PDF", [".txt"] = "Document texte",
                [".zip"] = "Dossier compressé", [".jpg"] = "Fichier JPG", [".png"] = "Fichier PNG", [".mp4"] = "Fichier MP4"
            }),
        "de" => new(
            "Meine Ablage", "Meine Ablage (Arbeit)",
            "Arbeit", "Fotos", "Steuer 2026",
            "Projektplan_2026.url", "Haushaltsbuch 2026.txt", "Vertrag.zip", "Reisevideo.mp4", "Familienfoto.jpg",
            "Entwürfe", "Zeitplan.url", "Lieferdaten.zip",
            "Reisefotos",
            "Alter Entwurf.txt", "Beleg.png", "Konzept.txt", "Konzept_Final.txt", "Meer.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "Dateiordner", [".url"] = "Internetverknüpfung", [".xlsx"] = "Microsoft Excel-Arbeitsblatt",
                [".docx"] = "Microsoft Word-Dokument", [".pdf"] = "PDF-Datei", [".txt"] = "Textdokument",
                [".zip"] = "ZIP-komprimierter Ordner", [".jpg"] = "JPG-Datei", [".png"] = "PNG-Datei", [".mp4"] = "MP4-Datei"
            }),
        "id" => new(
            "Drive Saya", "Drive Saya (Kerja)",
            "Kerja", "Foto", "Pajak 2026",
            "Rencana_Proyek_2026.url", "Anggaran 2026.txt", "Kontrak.zip", "Video Liburan.mp4", "Foto Keluarga.jpg",
            "Draf Desain", "Jadwal.url", "File Final.zip",
            "Foto Liburan",
            "Draf Lama.txt", "Struk.png", "Proposal.txt", "Proposal_Final.txt", "Pantai.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "Folder file", [".url"] = "Pintasan Internet", [".xlsx"] = "Lembar Kerja Microsoft Excel",
                [".docx"] = "Dokumen Microsoft Word", [".pdf"] = "File PDF", [".txt"] = "Dokumen Teks",
                [".zip"] = "Folder Terkompresi (zip)", [".jpg"] = "File JPG", [".png"] = "File PNG", [".mp4"] = "File MP4"
            }),
        "th" => new(
            "ไดรฟ์ของฉัน", "ไดรฟ์ของฉัน (งาน)",
            "งาน", "รูปภาพ", "ภาษี 2026",
            "แผนโครงการ_2026.url", "บัญชีรายรับ 2026.txt", "สัญญา.zip", "วิดีโอท่องเที่ยว.mp4", "ภาพครอบครัว.jpg",
            "แบบร่างงาน", "ตารางงาน.url", "ไฟล์ส่งมอบ.zip",
            "ภาพท่องเที่ยว",
            "ฉบับร่างเก่า.txt", "ใบเสร็จ.png", "ข้อเสนอ.txt", "ข้อเสนอ_ฉบับสมบูรณ์.txt", "ทะเล.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "โฟลเดอร์ไฟล์", [".url"] = "ทางลัดอินเทอร์เน็ต", [".xlsx"] = "เวิร์กชีต Microsoft Excel",
                [".docx"] = "เอกสาร Microsoft Word", [".pdf"] = "ไฟล์ PDF", [".txt"] = "เอกสารข้อความ",
                [".zip"] = "โฟลเดอร์บีบอัด (zip)", [".jpg"] = "ไฟล์ JPG", [".png"] = "ไฟล์ PNG", [".mp4"] = "ไฟล์ MP4"
            }),
        "vi" => new(
            "Drive của tôi", "Drive của tôi (Công việc)",
            "Công việc", "Ảnh", "Thuế 2026",
            "Ke_Hoach_Du_An_2026.url", "Chi tiêu 2026.txt", "Hợp đồng.zip", "Video du lịch.mp4", "Ảnh gia đình.jpg",
            "Bản thiết kế", "Lịch trình.url", "Tệp bàn giao.zip",
            "Ảnh du lịch",
            "Bản nháp cũ.txt", "Hóa đơn.png", "Đề xuất.txt", "Đề xuất_Cuối.txt", "Biển.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "Thư mục tệp", [".url"] = "Lối tắt Internet", [".xlsx"] = "Trang tính Microsoft Excel",
                [".docx"] = "Tài liệu Microsoft Word", [".pdf"] = "Tệp PDF", [".txt"] = "Tài liệu Văn bản",
                [".zip"] = "Thư mục nén (zip)", [".jpg"] = "Tệp JPG", [".png"] = "Tệp PNG", [".mp4"] = "Tệp MP4"
            }),
        _ => new(
            "マイドライブ", "マイドライブ (仕事用)",
            "仕事", "写真", "確定申告 2026",
            "企画書_2026.url", "家計簿 2026.txt", "契約書.zip", "旅行の動画.mp4", "家族写真.jpg",
            "デザイン案", "進行表.url", "納品データ.zip",
            "旅行の写真",
            "古い下書き.txt", "領収書.png", "企画書.txt", "企画書_最終版.txt", "海.jpg",
            new Dictionary<string, string>
            {
                ["folder"] = "ファイル フォルダー", [".url"] = "インターネット ショートカット", [".xlsx"] = "Microsoft Excel ワークシート",
                [".docx"] = "Microsoft Word 文書", [".pdf"] = "PDF ファイル", [".txt"] = "テキスト ドキュメント",
                [".zip"] = "圧縮 (zip 形式) フォルダー", [".jpg"] = "JPG ファイル", [".png"] = "PNG ファイル", [".mp4"] = "MP4 ファイル"
            })
    };

    private static string? LocalizedTypeName(SampleLocale sample, string name, bool isDirectory)
    {
        var kind = isDirectory ? "folder" : Path.GetExtension(name).ToLowerInvariant();
        return sample.TypeNames.TryGetValue(kind, out var label) ? label : null;
    }

    private static string[] ExpectedFilesFor(string suffix) =>
    [
        $"Screenshot-1-drives-{suffix}.png",
        $"Screenshot-2-explorer-transfer-{suffix}.png",
        $"Screenshot-3-drive-settings-{suffix}.png",
        $"Screenshot-4-demo-drive-{suffix}.png",
        $"Screenshot-5-tray-flyout-{suffix}.png"
    ];

    [Fact]
    public void Draws_the_store_listings_screenshots()
    {
        var rootOutput = Environment.GetEnvironmentVariable(RootVariable);
        var legacyOutput = Environment.GetEnvironmentVariable(FolderVariable);
        if (string.IsNullOrEmpty(rootOutput) && string.IsNullOrEmpty(legacyOutput)) return;

        var targets = new List<(StoreLocaleSpec Spec, string OutputDir)>();
        if (!string.IsNullOrEmpty(rootOutput))
        {
            var filterRaw = Environment.GetEnvironmentVariable(LangsVariable);
            var filter = string.IsNullOrWhiteSpace(filterRaw)
                ? null
                : new HashSet<string>(
                    filterRaw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    StringComparer.OrdinalIgnoreCase);

            foreach (var spec in AllLocales)
            {
                if (filter is not null
                    && !filter.Contains(spec.StoreLocale)
                    && !filter.Contains(spec.AppLang)
                    && !filter.Contains(spec.FileSuffix))
                {
                    continue;
                }
                targets.Add((spec, Path.Combine(rootOutput, spec.StoreLocale)));
            }
            Assert.NotEmpty(targets);
        }
        else
        {
            targets.Add((AllLocales[0], legacyOutput!));
        }

        _root = Path.Combine(TestIsolation.Root, "screenshots", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        var previousTheme = AppTheme.Current;
        try
        {
            OnSta(() =>
            {
                var previousCulture = Thread.CurrentThread.CurrentCulture;
                var previousUiCulture = Thread.CurrentThread.CurrentUICulture;
                try
                {
                    AppTheme.Start(AppTheme.Light);
                    foreach (var (spec, outputDir) in targets)
                    {
                        RenderLocale(spec, outputDir);
                    }
                }
                finally
                {
                    Thread.CurrentThread.CurrentCulture = previousCulture;
                    Thread.CurrentThread.CurrentUICulture = previousUiCulture;
                    Loc.SetForTesting(Loc.Source);
                    ShellIcons.TypeNameForTesting = null;
                    CryptDriveWindow.ShownFolderForTesting = null;
                    NativeUnlock.ResetForTesting();
                }
            });

            foreach (var (spec, outputDir) in targets)
            {
                foreach (var name in ExpectedFilesFor(spec.FileSuffix))
                    Assert.True(File.Exists(Path.Combine(outputDir, name)), $"Missing expected Store screenshot: {spec.StoreLocale}/{name}");
            }
        }
        finally
        {
            AppTheme.Start(previousTheme);
            MsixPackage.KindForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            VaultCatalog.IsDevModeForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = null;
            AppSettings.PathForTesting.Value = null;
            GoogleAuth.ClientFileForTesting.Value = null;
            GoogleAccounts.ForTesting.Value = null;
            GoogleAccount.SignedInForTesting.Value = null;
            DriveSpace.SetForTesting(null);
            DriveBackendFactory.ClearForTesting();
            DemoVault.LockAndCleanUpOnLicense();
            NativeUnlock.ResetForTesting();
        }
    }

    private void RenderLocale(StoreLocaleSpec spec, string output)
    {
        Directory.CreateDirectory(output);
        var sample = SampleFor(spec.AppLang);
        var localeWorkRoot = Path.Combine(_root!, spec.StoreLocale);
        var myDriveFolder = Path.Combine(localeWorkRoot, "sample-mydrive");
        var workDriveFolder = Path.Combine(localeWorkRoot, "sample-work");
        var explorerParent = Path.Combine(localeWorkRoot, "explorer");
        var workSyncFolder = Path.Combine(explorerParent, sample.WorkDriveName);
        Directory.CreateDirectory(myDriveFolder);
        Directory.CreateDirectory(workDriveFolder);
        Directory.CreateDirectory(workSyncFolder);

        FillMyDrive(myDriveFolder, sample);
        FillWorkDrive(workDriveFolder, sample);

        var myDriveLocation = VaultStorage.GoogleDrivePrefix + $"shot-mydrive-{spec.StoreLocale}-" + Guid.NewGuid().ToString("N");
        var workDriveLocation = VaultStorage.GoogleDrivePrefix + $"shot-work-{spec.StoreLocale}-" + Guid.NewGuid().ToString("N");
        DriveBackendFactory.ClearForTesting();
        DriveBackendFactory.RegisterForTesting(myDriveLocation, () => new LocalFolderPassthroughBackend(myDriveFolder));
        DriveBackendFactory.RegisterForTesting(workDriveLocation, () => new LocalFolderPassthroughBackend(workDriveFolder));

        var myDrive = new VaultProfile
        {
            Id = "shot-mydrive",
            Name = sample.MyDriveName,
            EncryptedFolder = myDriveLocation,
            DrivePath = "/" + sample.MyDriveName,
            AccountEmail = "sato.yuki@example.com",
            UsbDriveMount = true,
            UsbDriveLetter = "Z",
            IsMyDriveRoot = true
        };
        var workDrive = new VaultProfile
        {
            Id = "shot-work",
            Name = sample.WorkDriveName,
            EncryptedFolder = workDriveLocation,
            DrivePath = "/" + sample.MyDriveName,
            AccountEmail = "work@example.com",
            ExplorerSync = true,
            SyncFolder = workSyncFolder,
            IsMyDriveRoot = true
        };

        var settingsPath = Path.Combine(localeWorkRoot, "settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        var signedInRegistry = new GoogleAccountRegistry(null, null);
        signedInRegistry.AddForTesting("sato.yuki@example.com", sub: "sub-yuki-sato");
        signedInRegistry.AddForTesting("work@example.com", sub: "sub-work-studio");
        GoogleAccounts.ForTesting.Value = signedInRegistry;
        DriveSpace.SetForTesting((2L << 40, 312L << 30));
        MsixPackage.KindForTesting.Value = PackageKind.Store;
        StoreLicense.LicensedForTesting.Value = true;
        VaultCatalog.IsDevModeForTesting.Value = false;
        VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>(StringComparer.Ordinal)
        {
            [myDrive.Id] = 'Z'
        };
        CryptDriveWindow.ShownFolderForTesting = shown =>
            shown.Replace(explorerParent, @"C:\Users\you\PlainDrive", StringComparison.OrdinalIgnoreCase);

        new AppSettings
        {
            Vaults = [myDrive, workDrive],
            Theme = "",
            Language = spec.AppLang,
            ShowGoogleDocsShortcuts = true
        }.Save();

        Loc.SetForTesting(spec.AppLang);
        var culture = new CultureInfo(UiFonts.Tag(spec.AppLang));
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        ShellIcons.TypeNameForTesting = (name, isDir) => LocalizedTypeName(sample, name, isDir);

        var theme = ThemeMode.Light;
        const bool dark = false;

        NativeUnlock.ResetForTesting();
        NativeUnlock.Connect(myDrive);
        NativeUnlock.Connect(workDrive);

        using var workProvider = new CloudFilesProvider(workSyncFolder, new LocalFolderPassthroughBackend(workDriveFolder));

        // 1. Main Drives page & 3. Drive Settings dialog over Drives page
        {
            var window = NewWindow(workDrive.Id, workProvider, theme);
            try
            {
                Save(Draw(window, CryptDriveWindow.Page.Vaults, vaultId: null, theme, dark, spec.AppLang, "drives", windowHeight: 688),
                    Path.Combine(output, $"Screenshot-1-drives-{spec.FileSuffix}.png"));
                Save(Draw(window, CryptDriveWindow.Page.Vaults, vaultId: myDrive.Id, theme, dark, spec.AppLang, "drive_settings"),
                    Path.Combine(output, $"Screenshot-3-drive-settings-{spec.FileSuffix}.png"));
            }
            finally
            {
                window.AllowClose = true;
                window.Close();
            }
        }

        // 2. Dedicated Explorer + Active Transfer Window (speed waveform graph)
        // 5. Notification Area Flyout over Explorer
        {
            const double explorerWidth = VaultExplorerWindow.DefaultWidth;
            const double explorerHeight = VaultExplorerWindow.DefaultHeight;
            var explorer = DrawExplorer(myDrive, sample, theme, spec.AppLang);

            var transfer = DrawTransferWindow(myDrive, sample, theme, spec.AppLang);
            Save(Compose(explorer, explorerWidth, explorerHeight, dark, transfer, bottomRightInside: true),
                Path.Combine(output, $"Screenshot-2-explorer-transfer-{spec.FileSuffix}.png"));

            var flyout = DrawFlyout(myDrive, workDrive, sample, theme, spec.AppLang, workProvider);
            Save(Compose(explorer, explorerWidth, explorerHeight, dark, flyout, cornered: true),
                Path.Combine(output, $"Screenshot-5-tray-flyout-{spec.FileSuffix}.png"));
        }

        // 4. Pre-purchase unlicensed view: built-in localized Demo Drive & free OAuth check guidance
        {
            var emptyRegistry = new GoogleAccountRegistry(null, null);
            StoreLicense.LicensedForTesting.Value = false;
            GoogleAccounts.ForTesting.Value = emptyRegistry;
            GoogleAuth.ClientFileForTesting.Value = Path.Combine(localeWorkRoot, "no-google-client.json");
            DemoVault.LockAndCleanUpOnLicense();
            DemoVault.EnsureInitializedAndUnlocked();

            var demoWindow = new CryptDriveWindow(_ => null, () => []) { ThemeMode = theme };
            UseLanguage(demoWindow);
            try
            {
                Save(Draw(demoWindow, CryptDriveWindow.Page.Vaults, vaultId: null, theme, dark, spec.AppLang, "demo_drive"),
                    Path.Combine(output, $"Screenshot-4-demo-drive-{spec.FileSuffix}.png"));
            }
            finally
            {
                demoWindow.AllowClose = true;
                demoWindow.Close();
                DemoVault.LockAndCleanUpOnLicense();
                GoogleAuth.ClientFileForTesting.Value = null;
                GoogleAccounts.ForTesting.Value = signedInRegistry;
                StoreLicense.LicensedForTesting.Value = true;
            }
        }
    }

    private static void AssertNoStrayJapanese(DependencyObject root, string lang, string windowName)
    {
        if (lang == "ja") return;
        var stray = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in VisualDescendants(root))
        {
            if (node is TextBlock tb && tb.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(tb.Text))
            {
                var t = tb.Text.Trim();
                if (t != "日本語" && KanaRegex.IsMatch(t)) stray.Add(t);
            }
            else if (node is ContentControl cc && cc.Visibility == Visibility.Visible && cc.Content is string s && !string.IsNullOrWhiteSpace(s))
            {
                var t = s.Trim();
                if (t != "日本語" && KanaRegex.IsMatch(t)) stray.Add(t);
            }
        }
        Assert.True(stray.Count == 0, $"[{lang}/{windowName}] Stray untranslated Japanese UI strings: {string.Join(" | ", stray)}");
    }

    private static void OnSta(Action draw)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { draw(); }
            catch (Exception error) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(10)), "the screenshots were not drawn in time");
        failure?.Throw();
    }

    private static CryptDriveWindow NewWindow(string workDriveId, CloudFilesProvider workProvider, ThemeMode theme)
    {
        var window = new CryptDriveWindow(id => id == workDriveId ? workProvider : null, () => [workProvider]) { ThemeMode = theme };
        UseLanguage(window);
        return window;
    }

    private static void UseLanguage(Window window) => UiFonts.Apply(window);

    private static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Thread.Sleep(20);
    }

    private static void FillMyDrive(string root, SampleLocale sample)
    {
        var baseTime = new DateTime(2026, 11, 24, 14, 30, 0, DateTimeKind.Utc);
        foreach (var folder in new[] { sample.WorkFolder, sample.PhotosFolder, sample.TaxFolder })
        {
            var dir = Path.Combine(root, folder);
            Directory.CreateDirectory(dir);
            Directory.SetLastWriteTimeUtc(dir, baseTime.AddDays(-2));
        }

        WriteFile(Path.Combine(root, sample.PlanUrlFile),
            DriveNameCodec.BuildInternetShortcutBytes("sample-gdoc-plan", "https://docs.google.com/document/d/sample-gdoc-plan/edit"),
            baseTime.AddHours(-3));
        WriteFile(Path.Combine(root, sample.BudgetFile), new byte[12_800], baseTime.AddDays(-1));
        WriteFile(Path.Combine(root, sample.ContractFile), new byte[389_120], baseTime.AddDays(-3));
        WriteFile(Path.Combine(root, sample.VideoFile), new byte[8_400_000], baseTime.AddDays(-6));
        WriteFile(Path.Combine(root, sample.FamilyPhotoFile), new byte[1_240_000], baseTime.AddDays(-9));
    }

    private static void FillWorkDrive(string root, SampleLocale sample)
    {
        var baseTime = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(Path.Combine(root, sample.WorkDesignFolder));
        WriteFile(Path.Combine(root, sample.WorkScheduleUrl),
            DriveNameCodec.BuildInternetShortcutBytes("sample-gsheet-schedule", "https://docs.google.com/spreadsheets/d/sample-gsheet-schedule/edit"),
            baseTime);
        WriteFile(Path.Combine(root, sample.WorkDeliveryZip), new byte[640_000], baseTime.AddDays(-1));
    }

    private static void WriteFile(string path, byte[] bytes, DateTime modifiedUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, modifiedUtc);
    }

    private static RenderTargetBitmap DrawExplorer(VaultProfile drive, SampleLocale sample, ThemeMode theme, string lang)
    {
        var host = new ExplorerHost
        {
            Queue = new TransferQueue(System.Windows.Threading.Dispatcher.CurrentDispatcher),
            ShowTransfer = (_, _) => { },
            ProviderFor = _ => null,
            OpenSettings = _ => { }
        };
        var window = new VaultExplorerWindow(host, drive.Id) { ThemeMode = theme, ShowActivated = false, ShowInTaskbar = false };
        UseLanguage(window);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        (window.Left, window.Top, window.Width, window.Height) = (-20000, -20000, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight);
        try
        {
            window.Show();
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (window.RowsForTesting.Count < 8 && DateTime.UtcNow < end) Pump();
            Assert.Equal(8, window.RowsForTesting.Count);
            window.ListForTesting.SelectedItem = window.RowsForTesting.FirstOrDefault(row => row.Name == sample.PlanUrlFile);
            Pump();
            var root = (FrameworkElement)window.Content;
            var shot = Shot(root, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight);
            AssertNoStrayJapanese(root, lang, "explorer");
            return shot;
        }
        finally { window.Close(); }
    }

    private static (RenderTargetBitmap Image, double Width, double Height) DrawTransferWindow(
        VaultProfile drive, SampleLocale sample, ThemeMode theme, string lang)
    {
        var from = $@"C:\Users\you\Pictures\{sample.TransferFolderName}";
        var to = $@"Z:\{sample.PhotosFolder}";
        var job = new TransferJob(Loc.F("{0} をアップロード", sample.TransferFolderName), to, (_, token) => Task.Delay(Timeout.Infinite, token), drive.Id) { Kind = TransferKind.Upload };
        job.State = TransferState.Running;
        job.Progress = new TransferProgress(Path.Combine(from, "IMG_2048.jpg"), 734L << 20, 1210L << 20, 18.4 * (1 << 20), TimeSpan.FromSeconds(26), 41, 96);
        var window = new TransferStatusWindow { ThemeMode = theme, ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
        UseLanguage(window);
        try
        {
            window.Add(job, new TransferPlaces(from, to));
            var section = window.SectionOf(job)!;
            for (var second = 0; second < 40; second++)
                section.History.Sample(TimeSpan.FromSeconds(second + 2), (14 + 5 * Math.Sin(second / 4.0) + second % 7 * 0.4) * (1 << 20));
            window.Refresh();
            window.Show();
            Pump();
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(TransferStatusWindow.WindowWidth, double.PositiveInfinity));
            var height = Math.Ceiling(root.DesiredSize.Height);
            var shot = Shot(root, TransferStatusWindow.WindowWidth, height);
            AssertNoStrayJapanese(root, lang, "transfer");
            return (shot, TransferStatusWindow.WindowWidth, height);
        }
        finally
        {
            job.Cancel();
            window.Close();
        }
    }

    private static (RenderTargetBitmap Image, double Width, double Height) DrawFlyout(
        VaultProfile myDrive, VaultProfile workDrive, SampleLocale sample, ThemeMode theme, string lang, CloudFilesProvider workProvider)
    {
        var window = NewWindow(workDrive.Id, workProvider, theme);
        var now = DateTime.Now;
        var log = new ActivityLog { Clock = () => now };
        window.Queue.Activities = log;
        void At(TimeSpan ago, Action add) { now = DateTime.Now - ago; add(); }
        At(TimeSpan.FromHours(2), () => log.AddDeleted(myDrive.Id, $"{sample.WorkFolder}/{sample.OldDraftFile}", false));
        At(TimeSpan.FromMinutes(52), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, sample.PhotosFolder,
            Enumerable.Range(1, 48).Select(index => ($"{sample.PhotosFolder}/IMG_{2000 + index}.jpg", false)).ToList()));
        At(TimeSpan.FromMinutes(31), () => log.AddItems(workDrive.Id, ActivityKind.Moved, sample.TaxFolder, [($"{sample.TaxFolder}/{sample.ReceiptFile}", false)]));
        At(TimeSpan.FromMinutes(18), () => log.Add(new ActivityRecord(myDrive.Id, ActivityKind.Renamed, sample.PlanFinalFile, $"{sample.WorkFolder}/{sample.PlanFinalFile}", false, sample.WorkFolder, now, OldName: sample.PlanOldFile)));
        At(TimeSpan.FromMinutes(9), () => log.AddItems(myDrive.Id, ActivityKind.SavedToPc, @"C:\Users\you\Downloads", [($@"C:\Users\you\Downloads\{sample.BudgetFile}", false)], onPc: true));
        At(TimeSpan.FromMinutes(4), () => log.AddDownloaded(myDrive.Id, $"{sample.PhotosFolder}/{sample.FamilyPhotoFile}"));
        At(TimeSpan.FromSeconds(20), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, sample.PhotosFolder, [($"{sample.PhotosFolder}/{sample.BeachPhotoFile}", false)]));
        now = DateTime.Now;
        var started = new TaskCompletionSource();
        var running = new TransferJob(Loc.F("{0} をアップロード", sample.VideoFile), sample.PhotosFolder, async (job, token) =>
        {
            window.Queue.Report(job, new TransferProgress(sample.VideoFile, 734L << 20, 1210L << 20, 18.4 * (1 << 20), TimeSpan.FromSeconds(26), 0, 1), "");
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, myDrive.Id) { Kind = TransferKind.Upload, IconName = sample.VideoFile, IconIsDirectory = false };
        var flyout = new TrayFlyoutWindow(window, new TrayFlyoutActions(() => { }, _ => { }, () => { }, () => { }, (_, _, _) => { }, (_, _) => { })) { ThemeMode = theme };
        UseLanguage(flyout);
        try
        {
            window.Queue.Enqueue(running);
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!started.Task.IsCompleted && DateTime.UtcNow < end) Pump();
            Pump();
            typeof(CryptDriveWindow).GetMethod("UpdateActivity", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
            Pump();
            flyout.RefreshAll();
            Pump();
            const double width = TrayFlyoutWindow.FlyoutWidth, height = TrayFlyoutWindow.FlyoutHeight;
            var root = (FrameworkElement)flyout.Content;
            var shot = Shot(root, width, height);
            AssertNoStrayJapanese(root, lang, "flyout");
            return (shot, width, height);
        }
        finally
        {
            running.Cancel();
            flyout.Close();
            window.AllowClose = true;
            window.Close();
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!running.Finished.IsCompleted && DateTime.UtcNow < end) Pump();
        }
    }

    private static BitmapSource Draw(
        CryptDriveWindow window, CryptDriveWindow.Page page, string? vaultId, ThemeMode theme, bool dark,
        string lang, string windowName, double windowHeight = CryptDriveWindow.DefaultHeight)
    {
        const double width = CryptDriveWindow.DefaultWidth;
        var height = windowHeight;
        window.BuildPageForTesting(page, width);
        var root = (FrameworkElement)window.Content;
        var shot = Shot(root, width, height);
        if (vaultId is null)
        {
            AssertNoStrayJapanese(root, lang, windowName);
            return Compose(shot, width, height, dark);
        }
        var dialog = window.BuildVaultSettingsWindow(vaultId)!;
        try
        {
            dialog.ThemeMode = theme;
            UseLanguage(dialog);
            var content = (FrameworkElement)dialog.Content;
            foreach (var button in LogicalDescendants(content).OfType<Button>().Where(button => button.IsDefault))
                button.Style = (Style)window.FindResource("AccentButtonStyle");
            foreach (var combo in LogicalDescendants(content).OfType<ComboBox>())
            {
                if (combo.SelectedItem is ComboBoxItem { Content: FrameworkElement chosen })
                {
                    chosen.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    chosen.Arrange(new Rect(chosen.DesiredSize));
                    var index = combo.SelectedIndex;
                    combo.SelectedIndex = -1;
                    combo.SelectedIndex = index;
                }
            }
            content.Measure(new Size(dialog.Width, double.PositiveInfinity));
            var dialogHeight = Math.Ceiling(content.DesiredSize.Height);
            var dialogShot = Shot(content, dialog.Width, dialogHeight);
            AssertNoStrayJapanese(content, lang, windowName);
            return Compose(shot, width, height, dark, (dialogShot, dialog.Width, dialogHeight));
        }
        finally { window.CloseVaultSettingsForTesting(); }
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var inner in VisualDescendants(child)) yield return inner;
        }
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var inner in LogicalDescendants(child)) yield return inner;
        }
    }

    private static RenderTargetBitmap Shot(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        var shot = new RenderTargetBitmap((int)Math.Ceiling(width * Scale), (int)Math.Ceiling(height * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        shot.Render(root);
        return shot;
    }

    private static SolidColorBrush WindowBack(bool dark) => new(dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));

    private static BitmapSource Compose(BitmapSource shot, double width, double height, bool dark, (RenderTargetBitmap Image, double Width, double Height)? over = null, bool cornered = false, bool bottomRightInside = false)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // PlainDrive sky-blue Store backdrop (matches Generate-StoreAssets.ps1)
            var background = dark
                ? new LinearGradientBrush(Color.FromRgb(0x0F, 0x27, 0x3D), Color.FromRgb(0x09, 0x13, 0x21), new Point(0, 0), new Point(1, 1))
                : new LinearGradientBrush(Color.FromRgb(0xF0, 0xF9, 0xFF), Color.FromRgb(0xBA, 0xE6, 0xFD), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(background, null, new Rect(0, 0, 1920, 1080));
            var frame = new Rect((1920 - width * Scale) / 2 - (cornered ? 150 : 0), (1080 - height * Scale) / 2, width * Scale, height * Scale);
            DrawWindow(dc, frame, shot, dark, 12, 5);
            if (over is { } small)
            {
                var size = new Size(small.Width * Scale, small.Height * Scale);
                var place = cornered
                    ? new Rect(new Point(1920 - size.Width - 40, 1080 - size.Height - 40), size)
                    : bottomRightInside
                        ? new Rect(new Point(frame.Right - size.Width - 36, frame.Bottom - size.Height - 48), size)
                        : new Rect(new Point(frame.X + (frame.Width - size.Width) / 2, frame.Y + (frame.Height - size.Height) / 2), size);
                DrawWindow(dc, place, small.Image, dark, 14, 7);
            }
        }
        var image = new RenderTargetBitmap(1920, 1080, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        return image;
    }

    private static void DrawWindow(DrawingContext dc, Rect frame, BitmapSource shot, bool dark, int rings, byte shade)
    {
        for (var ring = 1; ring <= rings; ring++)
        {
            var spread = ring * 2.5;
            var shadow = dark ? Color.FromArgb((byte)(shade * 2), 0, 0, 0) : Color.FromArgb(shade, 0x0C, 0x4A, 0x6E);
            dc.DrawRoundedRectangle(new SolidColorBrush(shadow), null, new Rect(frame.X - spread, frame.Y - spread + 10, frame.Width + 2 * spread, frame.Height + 2 * spread), 10 + spread, 10 + spread);
        }
        var corners = new RectangleGeometry(frame, 10, 10);
        dc.PushClip(corners);
        dc.DrawRectangle(WindowBack(dark), null, frame);
        dc.DrawImage(shot, frame);
        dc.Pop();
        var edge = dark ? Color.FromArgb(0x50, 0x80, 0x80, 0x80) : Color.FromArgb(0x30, 0, 0, 0);
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(edge), 1), corners);
    }

    private static void Save(BitmapSource image, string path)
    {
        // 24-bit opaque RGB (zero alpha channel) for Microsoft Store Partner Center compliance.
        var opaque = new FormatConvertedBitmap(image, PixelFormats.Rgb24, null, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(opaque));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    // =========================================================================
    // High-Impact 1920 x 1080 Japanese Store Showcase PNGs (Showcase-1..5)
    // Rendered via Headless Microsoft Edge (HTML5 + CSS3, Noto Sans JP 900 + palt)
    // compositing genuine 2x dark-mode PlainDrive WPF UI captures.
    // =========================================================================

    [Fact]
    public void Showcase_file_names_and_safe_zone_constants_hold()
    {
        Assert.Equal(5, ExpectedShowcaseFiles.Length);
        Assert.All(ExpectedShowcaseFiles, name =>
        {
            Assert.StartsWith("Showcase-", name, StringComparison.Ordinal);
            Assert.EndsWith("-ja.png", name, StringComparison.Ordinal);
        });
        Assert.Equal(188, ShowcaseLeftSafeX);
        Assert.Equal(1732, ShowcaseRightSafeX);
        Assert.Equal(52, ShowcaseTopSafeY);
        Assert.Equal(1036, ShowcaseBottomSafeY);
    }

    [Fact]
    public void Draws_five_high_impact_japanese_store_showcase_screenshots()
    {
        var output = Environment.GetEnvironmentVariable(ShowcaseVariable);
        if (string.IsNullOrWhiteSpace(output)) return;
        Directory.CreateDirectory(output);

        _root = Path.Combine(TestIsolation.Root, "store-showcase", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var tempWorkDir = Path.Combine(Path.GetTempPath(), $"pd-showcase-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkDir);

        var previousTheme = AppTheme.Current;
        var previousSandbox = AppSettings.SandboxFolder;
        var previousCulture = Thread.CurrentThread.CurrentCulture;
        var previousUiCulture = Thread.CurrentThread.CurrentUICulture;

        try
        {
            // CRITICAL ICON RULE: always render with official production Sky-Blue Store icons, never yellow dev icons.
            AppSettings.SandboxFolder = null;
            MsixPackage.KindForTesting.Value = PackageKind.Store;
            VaultCatalog.IsDevModeForTesting.Value = false;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = false;

            var edgePath = FindEdgeExecutable();
            var officialIconDataUri = ToPngDataUri(FindOfficialPlainDriveIconPath());

            OnSta(() =>
            {
                try
                {
                    Loc.SetForTesting("ja");
                    var ja = new CultureInfo("ja-JP");
                    Thread.CurrentThread.CurrentCulture = ja;
                    Thread.CurrentThread.CurrentUICulture = ja;
                    var sample = SampleFor("ja");
                    ShellIcons.TypeNameForTesting = (name, isDir) => LocalizedTypeName(sample, name, isDir);
                    AppTheme.Start(AppTheme.Dark);

                    RenderShowcase1DirectUpload(Path.Combine(output, ExpectedShowcaseFiles[0]), sample, edgePath, tempWorkDir);
                    RenderShowcase2StandardModeShare(Path.Combine(output, ExpectedShowcaseFiles[1]), officialIconDataUri, edgePath, tempWorkDir);
                    RenderShowcase3MultiAccountDrives(Path.Combine(output, ExpectedShowcaseFiles[2]), sample, officialIconDataUri, edgePath, tempWorkDir);
                    RenderShowcase4VirtualUsbDrive(Path.Combine(output, ExpectedShowcaseFiles[3]), sample, officialIconDataUri, edgePath, tempWorkDir);
                    RenderShowcase5OneTimeBuyDemo(Path.Combine(output, ExpectedShowcaseFiles[4]), sample, officialIconDataUri, edgePath, tempWorkDir);
                }
                finally
                {
                    Thread.CurrentThread.CurrentCulture = previousCulture;
                    Thread.CurrentThread.CurrentUICulture = previousUiCulture;
                    Loc.SetForTesting(Loc.Source);
                    ShellIcons.TypeNameForTesting = null;
                    CryptDriveWindow.ShownFolderForTesting = null;
                    DemoVault.LockAndCleanUpOnLicense();
                    NativeUnlock.ResetForTesting();
                }
            });

            foreach (var fileName in ExpectedShowcaseFiles)
            {
                var path = Path.Combine(output, fileName);
                Assert.True(File.Exists(path), $"Missing PlainDrive Showcase image: {path}");
                var info = new FileInfo(path);
                Assert.True(info.Length > 50_000, $"Showcase image unexpectedly small: {path} ({info.Length} bytes)");
                using (var stream = File.OpenRead(path))
                {
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    Assert.Equal(ShowcaseCanvasWidth, frame.PixelWidth);
                    Assert.Equal(ShowcaseCanvasHeight, frame.PixelHeight);
                }
                var header = new byte[26];
                using (var raw = File.OpenRead(path))
                    Assert.Equal(header.Length, raw.Read(header, 0, header.Length));
                Assert.Equal(2, header[25]); // PNG color type 2 = 24-bit opaque RGB (zero alpha channel)
            }
        }
        finally
        {
            AppTheme.Start(previousTheme);
            AppSettings.SandboxFolder = previousSandbox;
            MsixPackage.KindForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            VaultCatalog.IsDevModeForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = null;
            AppSettings.PathForTesting.Value = null;
            GoogleAuth.ClientFileForTesting.Value = null;
            GoogleAccounts.ForTesting.Value = null;
            GoogleAccount.SignedInForTesting.Value = null;
            DriveSpace.SetForTesting(null);
            DriveBackendFactory.ClearForTesting();
            DemoVault.LockAndCleanUpOnLicense();
            NativeUnlock.ResetForTesting();
            try
            {
                if (Directory.Exists(tempWorkDir))
                    Directory.Delete(tempWorkDir, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string FindEdgeExecutable()
    {
        string[] candidates =
        [
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        ];
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException("Microsoft Edge executable (msedge.exe) not found for showcase rendering.");
    }

    private static string FindOfficialPlainDriveIconPath()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var pngPath = Path.Combine(folder!.FullName, "src", "CryptDrive", "StorePackage", "Assets", "Square44x44Logo.targetsize-256.png");
        Assert.True(File.Exists(pngPath), $"Official PlainDrive Store icon not found: {pngPath}");
        return pngPath;
    }

    private static string ToPngDataUri(string filePath) =>
        "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(filePath));

    private static string ToPngDataUri(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
    }

    private static RenderTargetBitmap ShotAtScale(FrameworkElement root, double width, double height, double scale)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        var shot = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        shot.Render(root);
        return shot;
    }

    private static CroppedBitmap CropFraction(BitmapSource source, double xFrac, double yFrac, double wFrac, double hFrac)
    {
        var x = Math.Clamp((int)Math.Round(source.PixelWidth * xFrac), 0, source.PixelWidth - 1);
        var y = Math.Clamp((int)Math.Round(source.PixelHeight * yFrac), 0, source.PixelHeight - 1);
        var w = Math.Clamp((int)Math.Round(source.PixelWidth * wFrac), 1, source.PixelWidth - x);
        var h = Math.Clamp((int)Math.Round(source.PixelHeight * hFrac), 1, source.PixelHeight - y);
        return new CroppedBitmap(source, new Int32Rect(x, y, w, h));
    }

    private static void RenderHtmlSlideToOpaquePng(string edgePath, string html, string outputPath, string workDir, string slideTag)
    {
        var slideDir = Path.Combine(workDir, slideTag);
        Directory.CreateDirectory(slideDir);
        var htmlPath = Path.Combine(slideDir, $"{slideTag}.html");
        var rawPngPath = Path.Combine(slideDir, $"{slideTag}-raw.png");
        var profileDir = Path.Combine(slideDir, "edge-profile");
        File.WriteAllText(htmlPath, html, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var fileUri = new Uri(htmlPath).AbsoluteUri;
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = edgePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--headless=new");
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("--disable-extensions");
        psi.ArgumentList.Add("--disable-background-networking");
        psi.ArgumentList.Add("--allow-file-access-from-files");
        psi.ArgumentList.Add("--hide-scrollbars");
        psi.ArgumentList.Add("--run-all-compositor-stages-before-draw");
        psi.ArgumentList.Add("--force-device-scale-factor=2");
        psi.ArgumentList.Add($"--window-size={ShowcaseCanvasWidth},{ShowcaseCanvasHeight}");
        psi.ArgumentList.Add($"--user-data-dir={profileDir}");
        psi.ArgumentList.Add($"--screenshot={rawPngPath}");
        psi.ArgumentList.Add(fileUri);

        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start headless Microsoft Edge.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Headless Microsoft Edge timed out rendering {slideTag}.");
        }
        Task.WaitAll([stdoutTask, stderrTask], 5_000);
        if (!File.Exists(rawPngPath))
        {
            throw new IOException($"Headless Edge failed to output {rawPngPath} (exit={proc.ExitCode}): {stderrTask.Result}");
        }

        // Load 2x super-sampled screenshot and downsample cleanly to exact 1920 x 1080, 24-bit opaque RGB (Bgr24 -> PNG color type 2).
        var rawBmp = new BitmapImage();
        rawBmp.BeginInit();
        rawBmp.CacheOption = BitmapCacheOption.OnLoad;
        rawBmp.UriSource = new Uri(rawPngPath, UriKind.Absolute);
        rawBmp.EndInit();
        rawBmp.Freeze();

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(rawBmp, new Rect(0, 0, ShowcaseCanvasWidth, ShowcaseCanvasHeight));
        }
        var downsampled = new RenderTargetBitmap(ShowcaseCanvasWidth, ShowcaseCanvasHeight, 96, 96, PixelFormats.Pbgra32);
        downsampled.Render(visual);
        var opaque = new FormatConvertedBitmap(downsampled, PixelFormats.Bgr24, null, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(opaque));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private static string BuildShowcaseHtmlShell(
        string headlineLine1Html,
        string headlineLine2Html,
        double headlineFontPx,
        string extraCss,
        string stageInnerHtml)
    {
        var fontSizeStr = headlineFontPx.ToString("0.#", CultureInfo.InvariantCulture);
        return $$"""
<!DOCTYPE html>
<html lang="ja">
<head>
<meta charset="utf-8">
<style>
@font-face {
  font-family: 'Noto Sans JP';
  src: url('file:///C:/Windows/Fonts/NotoSansJP-VF.ttf') format('truetype'),
       local('Noto Sans JP');
  font-weight: 100 900;
  font-style: normal;
  font-display: block;
}

* {
  box-sizing: border-box;
  margin: 0;
  padding: 0;
}

html, body {
  width: 1920px;
  height: 1080px;
  overflow: hidden;
  font-family: 'Noto Sans JP', sans-serif;
  font-feature-settings: "palt" 1;
  font-kerning: normal;
  font-variant-numeric: tabular-nums;
  -webkit-font-smoothing: antialiased;
  text-rendering: geometricPrecision;
  color: #F8FAFC;
  background: #041527;
}

.canvas {
  position: relative;
  width: 1920px;
  height: 1080px;
  background:
    radial-gradient(ellipse 68% 42% at 50% 4%, rgba(56, 189, 248, 0.16) 0%, rgba(56, 189, 248, 0) 70%),
    radial-gradient(ellipse 58% 48% at 52% 68%, rgba(14, 165, 233, 0.18) 0%, rgba(14, 165, 233, 0) 72%),
    linear-gradient(142deg, #031120 0%, #051B33 46%, #082B4E 100%);
}

.canvas::before {
  content: "";
  position: absolute;
  inset: 0;
  background-image:
    linear-gradient(rgba(125, 211, 252, 0.045) 1px, transparent 1px),
    linear-gradient(90deg, rgba(125, 211, 252, 0.045) 1px, transparent 1px);
  background-size: 48px 48px;
  -webkit-mask-image: radial-gradient(ellipse 76% 72% at 50% 54%, #000 30%, transparent 100%);
  mask-image: radial-gradient(ellipse 76% 72% at 50% 54%, #000 30%, transparent 100%);
  pointer-events: none;
}

/* Strictly inside Microsoft Store carousel arrow safe zone: X in [188, 1732], Y in [52, 1036] */
.safe-stage {
  position: relative;
  z-index: 1;
  left: 188px;
  top: 52px;
  width: 1544px;
  height: 984px;
  display: flex;
  flex-direction: column;
}

.headline {
  font-weight: 900;
  font-size: {{fontSizeStr}}px;
  line-height: 1.26;
  letter-spacing: -0.03em;
  text-align: center;
  color: #F8FAFC;
  word-break: keep-all;
  white-space: nowrap;
  text-shadow: 0 4px 24px rgba(2, 10, 22, 0.55);
  margin-bottom: 34px;
}

.headline .hl {
  background: linear-gradient(92deg, #38BDF8 0%, #7DD3FC 100%);
  -webkit-background-clip: text;
  background-clip: text;
  -webkit-text-fill-color: transparent;
  filter: drop-shadow(0 4px 18px rgba(14, 165, 233, 0.34));
}

.headline .hl-emerald {
  background: linear-gradient(92deg, #34D399 0%, #6EE7B7 100%);
  -webkit-background-clip: text;
  background-clip: text;
  -webkit-text-fill-color: transparent;
  filter: drop-shadow(0 4px 18px rgba(16, 185, 129, 0.32));
}

.stage-body {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  justify-content: center;
}

.glass-panel {
  background: rgba(9, 25, 44, 0.84);
  border: 1px solid rgba(125, 211, 252, 0.22);
  border-radius: 16px;
  box-shadow:
    0 24px 56px rgba(2, 8, 18, 0.58),
    inset 0 1px 0 rgba(255, 255, 255, 0.08);
}

.wpf-frame {
  position: relative;
  border-radius: 14px;
  overflow: hidden;
  background: #1C1F26;
  border: 1.5px solid rgba(125, 211, 252, 0.34);
  box-shadow:
    0 28px 66px rgba(1, 7, 16, 0.72),
    0 0 0 1px rgba(255, 255, 255, 0.05) inset;
}

.wpf-frame img {
  display: block;
  width: 100%;
  height: auto;
}

{{extraCss}}
</style>
</head>
<body>
  <div class="canvas">
    <div class="safe-stage">
      <h1 class="headline">{{headlineLine1Html}}<br>{{headlineLine2Html}}</h1>
      <div class="stage-body">
        {{stageInnerHtml}}
      </div>
    </div>
  </div>
</body>
</html>
""";
    }

    private RenderTargetBitmap DrawShowcaseDarkExplorer(
        VaultProfile drive,
        string initialFolder,
        string selectedName,
        double logicalWidth,
        double logicalHeight,
        double scale,
        int expectedRows)
    {
        var host = new ExplorerHost
        {
            Queue = new TransferQueue(System.Windows.Threading.Dispatcher.CurrentDispatcher),
            ShowTransfer = (_, _) => { },
            ProviderFor = _ => null,
            OpenSettings = _ => { }
        };
        var window = new VaultExplorerWindow(host, drive.Id, path: initialFolder)
        {
            ThemeMode = ThemeMode.Dark,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            Width = logicalWidth,
            Height = logicalHeight
        };
        UseLanguage(window);
        try
        {
            window.Show();
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (window.RowsForTesting.Count < expectedRows && DateTime.UtcNow < end) Pump();
            Assert.Equal(expectedRows, window.RowsForTesting.Count);

            if (window.ListForTesting.View is GridView gridView && gridView.Columns.Count >= 5)
            {
                double[] compactWidths = [208, 44, 126, 118, 72];
                for (var i = 0; i < compactWidths.Length; i++)
                    gridView.Columns[i].Width = compactWidths[i];
                Pump();
            }

            window.ListForTesting.SelectedItem = window.RowsForTesting.FirstOrDefault(r => r.Name == selectedName);
            Pump();
            return ShotAtScale((FrameworkElement)window.Content, logicalWidth, logicalHeight, scale);
        }
        finally
        {
            window.Close();
        }
    }

    private static (RenderTargetBitmap Image, double Width, double Height) DrawShowcaseTransferCard(VaultProfile drive, double scale)
    {
        const string from = @"C:\Users\you\Desktop\旅行素材";
        const string to = @"マイドライブ\旅行の写真";
        var job = new TransferJob(Loc.F("{0} をアップロード", "旅行の動画.mp4"), to, (_, token) => Task.Delay(Timeout.Infinite, token), drive.Id)
        {
            Kind = TransferKind.Upload,
            State = TransferState.Running,
            Progress = new TransferProgress(
                Path.Combine(from, "旅行の動画.mp4"),
                (long)(2.92 * (1L << 30)),
                (long)(4.80 * (1L << 30)),
                92.4 * (1 << 20),
                TimeSpan.FromSeconds(21),
                2,
                3)
        };
        var window = new TransferStatusWindow
        {
            ThemeMode = ThemeMode.Dark,
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        UseLanguage(window);
        try
        {
            window.Add(job, new TransferPlaces(from, to));
            var section = window.SectionOf(job)!;
            for (var second = 0; second < 40; second++)
            {
                var mbps = second == 39 ? 92.4 : 82.0 + 9.5 * Math.Sin(second / 4.2) + (second % 5) * 1.1;
                section.History.Sample(TimeSpan.FromSeconds(second + 2), mbps * (1 << 20));
            }
            window.Refresh();
            window.Show();
            Pump();
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(TransferStatusWindow.WindowWidth, double.PositiveInfinity));
            var height = Math.Ceiling(root.DesiredSize.Height);
            return (ShotAtScale(root, TransferStatusWindow.WindowWidth, height, scale), TransferStatusWindow.WindowWidth, height);
        }
        finally
        {
            job.Cancel();
            window.Close();
        }
    }

    private static (RenderTargetBitmap Image, double Width, double Height) DrawShowcaseFlyoutAtScale(
        VaultProfile myDrive, VaultProfile workDrive, SampleLocale sample, CloudFilesProvider workProvider, double scale)
    {
        var window = NewWindow(workDrive.Id, workProvider, ThemeMode.Dark);
        var now = DateTime.Now;
        var log = new ActivityLog { Clock = () => now };
        window.Queue.Activities = log;
        void At(TimeSpan ago, Action add) { now = DateTime.Now - ago; add(); }
        At(TimeSpan.FromMinutes(48), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, "旅行の写真",
            Enumerable.Range(1, 24).Select(index => ($"旅行の写真/IMG_{2000 + index}.jpg", false)).ToList()));
        At(TimeSpan.FromMinutes(24), () => log.AddItems(workDrive.Id, ActivityKind.Uploaded, "デザイン案", [("デザイン案/企画書_2026.pdf", false)]));
        At(TimeSpan.FromMinutes(12), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, "旅行の写真", [("旅行の写真/家族写真.jpg", false)]));
        At(TimeSpan.FromMinutes(3), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, "旅行の写真", [("旅行の写真/旅行の動画.mp4", false)]));
        now = DateTime.Now;

        var flyout = new TrayFlyoutWindow(window, new TrayFlyoutActions(() => { }, _ => { }, () => { }, () => { }, (_, _, _) => { }, (_, _) => { })) { ThemeMode = ThemeMode.Dark };
        UseLanguage(flyout);
        try
        {
            typeof(CryptDriveWindow).GetMethod("UpdateActivity", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
            Pump();
            flyout.RefreshAll();
            Pump();
            const double width = TrayFlyoutWindow.FlyoutWidth, height = TrayFlyoutWindow.FlyoutHeight;
            var root = (FrameworkElement)flyout.Content;
            var shot = ShotAtScale(root, width, height, scale);
            return (shot, width, height);
        }
        finally
        {
            flyout.Close();
            window.AllowClose = true;
            window.Close();
        }
    }

    private (VaultProfile MyDrive, VaultProfile WorkDrive, string WorkSyncFolder, string WorkFolder, string ExplorerParent) SetupShowcaseTwoDrives(string tag, SampleLocale sample)
    {
        var workRoot = Path.Combine(_root!, tag);
        var myDriveFolder = Path.Combine(workRoot, "mydrive");
        var workDriveFolder = Path.Combine(workRoot, "workdrive");
        var explorerParent = Path.Combine(workRoot, "explorer");
        var workSyncFolder = Path.Combine(explorerParent, sample.WorkDriveName);
        Directory.CreateDirectory(myDriveFolder);
        Directory.CreateDirectory(workDriveFolder);
        Directory.CreateDirectory(workSyncFolder);

        var baseTime = new DateTime(2026, 11, 24, 14, 30, 0, DateTimeKind.Utc);
        foreach (var dirName in new[] { "旅行の写真", "仕事", "確定申告 2026" })
        {
            var d = Path.Combine(myDriveFolder, dirName);
            Directory.CreateDirectory(d);
            Directory.SetLastWriteTimeUtc(d, baseTime.AddDays(-2));
        }

        // Populate 旅行の写真 so Slide 1 Explorer shows マイドライブ > 旅行の写真 with clean complete rows
        var tripDir = Path.Combine(myDriveFolder, "旅行の写真");
        WriteFile(Path.Combine(tripDir, "旅行の動画.mp4"), new byte[12_400_000], baseTime.AddMinutes(-8));
        WriteFile(Path.Combine(tripDir, "家族写真.jpg"), new byte[2_840_000], baseTime.AddMinutes(-14));
        WriteFile(Path.Combine(tripDir, "企画書_最終版.pdf"), new byte[3_240_000], baseTime.AddHours(-2));
        WriteFile(Path.Combine(tripDir, "沖縄タイムラプス.mp4"), new byte[8_400_000], baseTime.AddDays(-1));
        WriteFile(Path.Combine(tripDir, "旅程メモ.txt"), new byte[12_800], baseTime.AddDays(-2));

        WriteFile(Path.Combine(myDriveFolder, "企画書_2026.url"),
            DriveNameCodec.BuildInternetShortcutBytes("sc-gdoc-plan", "https://docs.google.com/document/d/sc-gdoc-plan/edit"),
            baseTime.AddHours(-4));
        WriteFile(Path.Combine(myDriveFolder, "家族写真.jpg"), new byte[1_240_000], baseTime.AddDays(-5));

        FillWorkDrive(workDriveFolder, sample);

        var myLoc = VaultStorage.GoogleDrivePrefix + $"sc-{tag}-my-" + Guid.NewGuid().ToString("N");
        var workLoc = VaultStorage.GoogleDrivePrefix + $"sc-{tag}-work-" + Guid.NewGuid().ToString("N");
        DriveBackendFactory.ClearForTesting();
        DriveBackendFactory.RegisterForTesting(myLoc, () => new LocalFolderPassthroughBackend(myDriveFolder));
        DriveBackendFactory.RegisterForTesting(workLoc, () => new LocalFolderPassthroughBackend(workDriveFolder));

        var myDrive = new VaultProfile
        {
            Id = $"sc-{tag}-my",
            Name = "マイドライブ",
            EncryptedFolder = myLoc,
            DrivePath = "/マイドライブ",
            AccountEmail = "sato.yuki@example.com",
            UsbDriveMount = true,
            UsbDriveLetter = "Z",
            IsMyDriveRoot = true
        };
        var workDrive = new VaultProfile
        {
            Id = $"sc-{tag}-work",
            Name = "マイドライブ (仕事用)",
            EncryptedFolder = workLoc,
            DrivePath = "/マイドライブ",
            AccountEmail = "work@example.com",
            ExplorerSync = true,
            SyncFolder = workSyncFolder,
            IsMyDriveRoot = true
        };

        var settingsPath = Path.Combine(workRoot, "settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        var registry = new GoogleAccountRegistry(null, null);
        registry.AddForTesting("sato.yuki@example.com", sub: "sub-yuki-sato");
        registry.AddForTesting("work@example.com", sub: "sub-work-studio");
        GoogleAccounts.ForTesting.Value = registry;
        DriveSpace.SetForTesting((2L << 40, 312L << 30));
        StoreLicense.LicensedForTesting.Value = true;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>(StringComparer.Ordinal) { [myDrive.Id] = 'Z' };
        CryptDriveWindow.ShownFolderForTesting = shown =>
            shown.Replace(explorerParent, @"C:\Users\you\PlainDrive", StringComparison.OrdinalIgnoreCase);

        new AppSettings
        {
            Vaults = [myDrive, workDrive],
            Theme = AppTheme.Dark,
            Language = "ja",
            ShowGoogleDocsShortcuts = true
        }.Save();

        NativeUnlock.ResetForTesting();
        NativeUnlock.Connect(myDrive);
        NativeUnlock.Connect(workDrive);

        return (myDrive, workDrive, workSyncFolder, workDriveFolder, explorerParent);
    }

    private void RenderShowcase1DirectUpload(string outputPath, SampleLocale sample, string edgePath, string tempWorkDir)
    {
        var (myDrive, _, _, _, _) = SetupShowcaseTwoDrives("s1", sample);

        // Genuine 2x dark-mode PlainDrive Explorer navigated into マイドライブ > 旅行の写真 (5 complete rows, zero bottom slicing)
        var explorerBmp = DrawShowcaseDarkExplorer(
            myDrive,
            initialFolder: "旅行の写真",
            selectedName: "旅行の動画.mp4",
            logicalWidth: 760,
            logicalHeight: 506,
            scale: 2.5,
            expectedRows: 5);
        var explorerUri = ToPngDataUri(explorerBmp);

        // Genuine 2x dark-mode TransferStatusWindow showing live 92.4 MB/s speed graph
        var (transferBmp, _, _) = DrawShowcaseTransferCard(myDrive, scale: 2.5);
        var transferUri = ToPngDataUri(transferBmp);

        const string extraCss = """
.s1-layout {
  display: grid;
  grid-template-columns: 372px 132px 1fr;
  align-items: center;
  gap: 0;
  height: 100%;
}

.pc-source-card {
  padding: 26px 24px 24px 24px;
  display: flex;
  flex-direction: column;
  gap: 18px;
}

.pc-source-header {
  display: flex;
  align-items: center;
  gap: 12px;
  padding-bottom: 14px;
  border-bottom: 1px solid rgba(148, 163, 184, 0.16);
}

.pc-source-title {
  font-size: 21px;
  font-weight: 700;
  color: #F1F5F9;
  letter-spacing: -0.01em;
}

.pc-source-sub {
  font-size: 14px;
  font-weight: 500;
  color: #94A3B8;
  margin-top: 2px;
}

.file-stack {
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.file-item {
  display: flex;
  align-items: center;
  gap: 14px;
  padding: 14px 16px;
  border-radius: 12px;
  background: rgba(15, 39, 68, 0.78);
  border: 1px solid rgba(56, 189, 248, 0.22);
}

.file-item.primary {
  background: linear-gradient(135deg, rgba(14, 165, 233, 0.24) 0%, rgba(15, 39, 68, 0.92) 100%);
  border-color: rgba(56, 189, 248, 0.56);
  box-shadow: 0 8px 22px rgba(14, 165, 233, 0.18);
}

.file-icon {
  width: 40px;
  height: 40px;
  border-radius: 10px;
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.file-icon.vid { background: rgba(56, 189, 248, 0.18); color: #38BDF8; }
.file-icon.img { background: rgba(16, 185, 129, 0.18); color: #34D399; }
.file-icon.doc { background: rgba(125, 211, 252, 0.16); color: #7DD3FC; }

.file-meta {
  min-width: 0;
  flex: 1;
}

.file-name {
  font-size: 17px;
  font-weight: 700;
  color: #F8FAFC;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.file-size {
  font-size: 14px;
  font-weight: 500;
  color: #7DD3FC;
  margin-top: 2px;
}

.pc-source-note {
  font-size: 14px;
  font-weight: 500;
  line-height: 1.55;
  color: #94A3B8;
  padding-top: 12px;
  border-top: 1px solid rgba(148, 163, 184, 0.14);
}

.dd-bridge {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 10px;
  padding: 0 6px;
}

.dd-label {
  font-size: 14px;
  font-weight: 700;
  color: #BAE6FD;
  text-align: center;
  line-height: 1.35;
}

.dd-shortcut {
  font-size: 14px;
  font-weight: 700;
  color: #38BDF8;
  letter-spacing: 0.01em;
}

.s1-explorer-stage {
  position: relative;
  width: 100%;
  padding-bottom: 66px;
}

.s1-explorer-frame {
  width: 100%;
}

.s1-transfer-dock {
  position: absolute;
  right: 18px;
  bottom: 0;
  width: 472px;
  border-radius: 14px;
  overflow: hidden;
  background: #1C1F26;
  border: 2px solid rgba(56, 189, 248, 0.78);
  box-shadow:
    0 24px 56px rgba(1, 7, 16, 0.85),
    0 0 28px rgba(56, 189, 248, 0.24);
}

.s1-transfer-dock img {
  display: block;
  width: 100%;
  height: auto;
}
""";

        var stageHtml = $$"""
<div class="s1-layout">
  <div class="glass-panel pc-source-card">
    <div class="pc-source-header">
      <svg width="32" height="32" viewBox="0 0 24 24" fill="none">
        <rect x="3" y="4" width="18" height="12" rx="2" stroke="#38BDF8" stroke-width="2"/>
        <path d="M1 19H23" stroke="#7DD3FC" stroke-width="2" stroke-linecap="round"/>
      </svg>
      <div>
        <div class="pc-source-title">PC のファイル</div>
        <div class="pc-source-sub">デスクトップ・フォルダーから選択</div>
      </div>
    </div>
    <div class="file-stack">
      <div class="file-item primary">
        <div class="file-icon vid">
          <svg width="22" height="22" viewBox="0 0 24 24" fill="none"><rect x="3" y="5" width="18" height="14" rx="2.5" stroke="currentColor" stroke-width="2"/><path d="M10 9.5L15 12L10 14.5V9.5Z" fill="currentColor"/></svg>
        </div>
        <div class="file-meta">
          <div class="file-name">旅行の動画.mp4</div>
          <div class="file-size">4.8 GB</div>
        </div>
      </div>
      <div class="file-item">
        <div class="file-icon img">
          <svg width="22" height="22" viewBox="0 0 24 24" fill="none"><rect x="3" y="4" width="18" height="16" rx="2.5" stroke="currentColor" stroke-width="2"/><circle cx="8.5" cy="9" r="1.5" fill="currentColor"/><path d="M4 17L9 12L13 16L16 13L20 17" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>
        </div>
        <div class="file-meta">
          <div class="file-name">家族写真.jpg</div>
          <div class="file-size">12.4 MB</div>
        </div>
      </div>
      <div class="file-item">
        <div class="file-icon doc">
          <svg width="22" height="22" viewBox="0 0 24 24" fill="none"><path d="M6 3H14L19 8V20C19 20.6 18.6 21 18 21H6C5.4 21 5 20.6 5 20V4C5 3.4 5.4 3 6 3Z" stroke="currentColor" stroke-width="2"/><path d="M14 3V8H19" stroke="currentColor" stroke-width="2"/><path d="M8.5 13H15.5M8.5 16.5H13.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/></svg>
        </div>
        <div class="file-meta">
          <div class="file-name">企画書_最終版.pdf</div>
          <div class="file-size">3.2 MB</div>
        </div>
      </div>
    </div>
    <div class="pc-source-note">一時コピーを作らず、そのまま<br>Google ドライブへ直接アップロード</div>
  </div>

  <div class="dd-bridge">
    <div class="dd-label">ドラッグ＆<br>ドロップ</div>
    <svg width="108" height="44" viewBox="0 0 108 44" fill="none">
      <defs>
        <linearGradient id="ddGrad" x1="0" y1="22" x2="100" y2="22" gradientUnits="userSpaceOnUse">
          <stop offset="0%" stop-color="#0EA5E9" stop-opacity="0.25"/>
          <stop offset="60%" stop-color="#38BDF8"/>
          <stop offset="100%" stop-color="#BAE6FD"/>
        </linearGradient>
      </defs>
      <path d="M6 22H90" stroke="url(#ddGrad)" stroke-width="6" stroke-linecap="round"/>
      <path d="M78 10L96 22L78 34" stroke="#7DD3FC" stroke-width="6" stroke-linecap="round" stroke-linejoin="round"/>
    </svg>
    <div class="dd-shortcut">Ctrl + V</div>
  </div>

  <div class="s1-explorer-stage">
    <div class="wpf-frame s1-explorer-frame">
      <img src="{{explorerUri}}" alt="PlainDrive エクスプローラー">
    </div>
    <div class="s1-transfer-dock">
      <img src="{{transferUri}}" alt="92.4 MB/秒 ライブ転送速度グラフ">
    </div>
  </div>
</div>
""";

        var html = BuildShowcaseHtmlShell(
            headlineLine1Html: "専用エクスプローラーへ D&amp;D・貼り付けで、",
            headlineLine2Html: """PC 容量を使わず <span class="hl">Google ドライブへ直接アップロード！</span>""",
            headlineFontPx: 49,
            extraCss: extraCss,
            stageInnerHtml: stageHtml);

        RenderHtmlSlideToOpaquePng(edgePath, html, outputPath, tempWorkDir, "slide1");
    }

    private static void RenderShowcase2StandardModeShare(string outputPath, string officialIconDataUri, string edgePath, string tempWorkDir)
    {
        const string extraCss = """
.s2-layout {
  display: flex;
  flex-direction: column;
  gap: 24px;
  height: 100%;
  justify-content: center;
}

.win11-explorer {
  border-radius: 14px;
  overflow: hidden;
  background: #1C1F24;
  border: 1.5px solid rgba(125, 211, 252, 0.34);
  box-shadow: 0 28px 66px rgba(1, 7, 16, 0.72);
}

.win11-titlebar {
  height: 46px;
  background: #15181D;
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  padding: 0 14px 0 12px;
  border-bottom: 1px solid rgba(255, 255, 255, 0.06);
}

.win11-tab {
  height: 36px;
  padding: 0 18px 0 14px;
  background: #23272F;
  border-radius: 8px 8px 0 0;
  display: flex;
  align-items: center;
  gap: 10px;
  font-size: 15px;
  font-weight: 700;
  color: #F1F5F9;
}

.win11-tab img {
  width: 20px;
  height: 20px;
}

.win11-winbtns {
  display: flex;
  gap: 22px;
  align-items: center;
  height: 46px;
  color: #94A3B8;
  font-size: 15px;
}

.win11-addrbar {
  height: 52px;
  background: #23272F;
  padding: 0 18px;
  display: flex;
  align-items: center;
  gap: 14px;
  border-bottom: 1px solid rgba(255, 255, 255, 0.07);
}

.win11-nav-arrows {
  display: flex;
  gap: 14px;
  color: #94A3B8;
}

.win11-breadcrumb {
  flex: 1;
  height: 34px;
  background: #1A1D23;
  border: 1px solid rgba(255, 255, 255, 0.1);
  border-radius: 7px;
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 0 14px;
  font-size: 15px;
  font-weight: 500;
  color: #E2E8F0;
}

.win11-breadcrumb img {
  width: 18px;
  height: 18px;
}

.win11-crumb-sep {
  color: #64748B;
}

.win11-crumb-active {
  font-weight: 700;
  color: #7DD3FC;
}

.win11-search {
  width: 256px;
  height: 34px;
  background: #1A1D23;
  border: 1px solid rgba(255, 255, 255, 0.09);
  border-radius: 7px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 0 14px;
  font-size: 14px;
  color: #64748B;
}

.win11-body {
  display: grid;
  grid-template-columns: 356px 1fr;
  min-height: 458px;
}

.win11-sidebar {
  background: #1A1D23;
  border-right: 1px solid rgba(255, 255, 255, 0.07);
  padding: 16px 12px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.nav-item {
  height: 40px;
  border-radius: 8px;
  padding: 0 12px;
  display: flex;
  align-items: center;
  gap: 11px;
  font-size: 15px;
  font-weight: 500;
  color: #CBD5E1;
  white-space: nowrap;
}

.nav-item.active {
  background: rgba(56, 189, 248, 0.16);
  border: 1px solid rgba(56, 189, 248, 0.36);
  color: #F8FAFC;
  font-weight: 700;
}

.nav-item img {
  width: 20px;
  height: 20px;
  flex-shrink: 0;
}

.nav-divider {
  height: 1px;
  background: rgba(255, 255, 255, 0.08);
  margin: 8px 6px;
}

.win11-table-wrap {
  background: #1F232A;
  padding: 14px 22px 18px 22px;
}

.win11-table {
  width: 100%;
  border-collapse: collapse;
}

.win11-table th {
  text-align: left;
  font-size: 14px;
  font-weight: 500;
  color: #94A3B8;
  padding: 8px 12px 12px 12px;
  border-bottom: 1px solid rgba(255, 255, 255, 0.08);
}

.win11-table td {
  padding: 13px 12px;
  font-size: 16px;
  font-weight: 500;
  color: #E2E8F0;
  border-bottom: 1px solid rgba(255, 255, 255, 0.04);
}

.win11-table tr.selected td {
  background: rgba(56, 189, 248, 0.14);
}

.win11-table tr.selected td:first-child {
  border-radius: 8px 0 0 8px;
}

.win11-table tr.selected td:last-child {
  border-radius: 0 8px 8px 0;
}

.cell-name {
  display: flex;
  align-items: center;
  gap: 12px;
  font-weight: 700;
  color: #F8FAFC;
}

.cell-status {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  font-size: 14px;
  font-weight: 700;
}

.status-cloud {
  color: #38BDF8;
}

.status-ready {
  color: #34D399;
}

.cell-muted {
  color: #94A3B8;
  font-size: 15px;
}

.s2-benefit-row {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 24px;
}

.benefit-card {
  padding: 22px 26px;
  display: flex;
  align-items: flex-start;
  gap: 18px;
}

.benefit-bar {
  width: 5px;
  height: 62px;
  border-radius: 99px;
  flex-shrink: 0;
  margin-top: 2px;
}

.benefit-bar.cyan { background: linear-gradient(180deg, #38BDF8 0%, #0EA5E9 100%); }
.benefit-bar.emerald { background: linear-gradient(180deg, #34D399 0%, #10B981 100%); }

.benefit-title {
  font-size: 21px;
  font-weight: 700;
  color: #F8FAFC;
  letter-spacing: -0.02em;
}

.benefit-desc {
  font-size: 16px;
  font-weight: 500;
  color: #BAE6FD;
  margin-top: 6px;
  line-height: 1.45;
}
""";

        var stageHtml = $$"""
<div class="s2-layout">
  <div class="win11-explorer">
    <div class="win11-titlebar">
      <div class="win11-tab">
        <img src="{{officialIconDataUri}}" alt="PlainDrive">
        <span>PlainDrive - マイドライブ (仕事用)</span>
      </div>
      <div class="win11-winbtns"><span>─</span><span>□</span><span>✕</span></div>
    </div>
    <div class="win11-addrbar">
      <div class="win11-nav-arrows">
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><path d="M15 6L9 12L15 18" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><path d="M9 6L15 12L9 18" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><path d="M12 19V5M6 11L12 5L18 11" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>
      </div>
      <div class="win11-breadcrumb">
        <img src="{{officialIconDataUri}}" alt="">
        <span>PC</span>
        <span class="win11-crumb-sep">›</span>
        <span class="win11-crumb-active">PlainDrive - マイドライブ (仕事用)</span>
      </div>
      <div class="win11-search">
        <span>マイドライブ (仕事用) の検索</span>
        <svg width="15" height="15" viewBox="0 0 24 24" fill="none"><circle cx="11" cy="11" r="7" stroke="currentColor" stroke-width="2"/><path d="M20 20L16.5 16.5" stroke="currentColor" stroke-width="2" stroke-linecap="round"/></svg>
      </div>
    </div>

    <div class="win11-body">
      <div class="win11-sidebar">
        <div class="nav-item">
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><path d="M3 10.5L12 3L21 10.5V20H15V14H9V20H3V10.5Z" stroke="#94A3B8" stroke-width="1.8" stroke-linejoin="round"/></svg>
          <span>ホーム</span>
        </div>
        <div class="nav-item">
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><rect x="3" y="4" width="18" height="12" rx="2" stroke="#94A3B8" stroke-width="1.8"/><path d="M8 20H16" stroke="#94A3B8" stroke-width="1.8" stroke-linecap="round"/></svg>
          <span>デスクトップ</span>
        </div>
        <div class="nav-item">
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><path d="M12 4V15M7 10L12 15L17 10M4 20H20" stroke="#94A3B8" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>
          <span>ダウンロード</span>
        </div>
        <div class="nav-item">
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none"><path d="M6 3H14L19 8V20H6V3Z" stroke="#94A3B8" stroke-width="1.8" stroke-linejoin="round"/></svg>
          <span>ドキュメント</span>
        </div>
        <div class="nav-divider"></div>
        <div class="nav-item active">
          <img src="{{officialIconDataUri}}" alt="">
          <span>PlainDrive - マイドライブ (仕事用)</span>
        </div>
        <div class="nav-item">
          <img src="{{officialIconDataUri}}" alt="">
          <span>PlainDrive - マイドライブ</span>
        </div>
      </div>

      <div class="win11-table-wrap">
        <table class="win11-table">
          <thead>
            <tr>
              <th style="width: 34%;">名前</th>
              <th style="width: 21%;">状態</th>
              <th style="width: 20%;">更新日時</th>
              <th style="width: 15%;">種類</th>
              <th style="width: 10%; text-align: right;">サイズ</th>
            </tr>
          </thead>
          <tbody>
            <tr>
              <td><div class="cell-name"><svg width="20" height="20" viewBox="0 0 24 24" fill="#FBBF24"><path d="M3 6C3 4.9 3.9 4 5 4H10L12 6H19C20.1 6 21 6.9 21 8V18C21 19.1 20.1 20 19 20H5C3.9 20 3 19.1 3 18V6Z"/></svg>デザイン案</div></td>
              <td><span class="cell-status status-cloud"><svg width="17" height="17" viewBox="0 0 24 24" fill="none"><path d="M6.5 18H17.5C19.4 18 21 16.4 21 14.5C21 12.7 19.6 11.2 17.8 11C17.2 7.6 14.2 5 10.6 5C6.8 5 3.7 8 3.6 11.8C2.1 12.4 1 13.8 1 15.5C1 17 2.2 18 3.8 18H6.5Z" stroke="currentColor" stroke-width="2"/></svg>クラウド上</span></td>
              <td class="cell-muted">2026/11/24 14:30</td>
              <td class="cell-muted">フォルダー</td>
              <td class="cell-muted" style="text-align: right;"></td>
            </tr>
            <tr class="selected">
              <td><div class="cell-name"><svg width="20" height="20" viewBox="0 0 24 24" fill="none"><rect x="4" y="3" width="16" height="18" rx="2" stroke="#38BDF8" stroke-width="2"/><path d="M10 7H14M10 11H14M10 15H14" stroke="#38BDF8" stroke-width="2" stroke-linecap="round"/></svg>納品データ.zip</div></td>
              <td><span class="cell-status status-cloud"><svg width="17" height="17" viewBox="0 0 24 24" fill="none"><path d="M6.5 18H17.5C19.4 18 21 16.4 21 14.5C21 12.7 19.6 11.2 17.8 11C17.2 7.6 14.2 5 10.6 5C6.8 5 3.7 8 3.6 11.8C2.1 12.4 1 13.8 1 15.5C1 17 2.2 18 3.8 18H6.5Z" stroke="currentColor" stroke-width="2"/></svg>クラウド上</span></td>
              <td class="cell-muted">2026/11/23 18:12</td>
              <td class="cell-muted">ZIP フォルダー</td>
              <td class="cell-muted" style="text-align: right;">1.84 GB</td>
            </tr>
            <tr>
              <td><div class="cell-name"><svg width="20" height="20" viewBox="0 0 24 24" fill="none"><rect x="4" y="3" width="16" height="18" rx="2" stroke="#34D399" stroke-width="2"/><path d="M8 9H16M8 13H16M8 17H13" stroke="#34D399" stroke-width="1.8" stroke-linecap="round"/></svg>進行表.url</div></td>
              <td><span class="cell-status status-cloud"><svg width="17" height="17" viewBox="0 0 24 24" fill="none"><path d="M6.5 18H17.5C19.4 18 21 16.4 21 14.5C21 12.7 19.6 11.2 17.8 11C17.2 7.6 14.2 5 10.6 5C6.8 5 3.7 8 3.6 11.8C2.1 12.4 1 13.8 1 15.5C1 17 2.2 18 3.8 18H6.5Z" stroke="currentColor" stroke-width="2"/></svg>クラウド上</span></td>
              <td class="cell-muted">2026/11/24 11:05</td>
              <td class="cell-muted">Google シート</td>
              <td class="cell-muted" style="text-align: right;">1 KB</td>
            </tr>
            <tr>
              <td><div class="cell-name"><svg width="20" height="20" viewBox="0 0 24 24" fill="none"><path d="M6 3H14L19 8V20H6V3Z" stroke="#7DD3FC" stroke-width="2" stroke-linejoin="round"/><path d="M9 13H15M9 16.5H13" stroke="#7DD3FC" stroke-width="1.8" stroke-linecap="round"/></svg>企画書_最終版.txt</div></td>
              <td><span class="cell-status status-ready"><svg width="17" height="17" viewBox="0 0 24 24" fill="none"><circle cx="12" cy="12" r="9" stroke="currentColor" stroke-width="2"/><path d="M8.5 12.3L10.8 14.6L15.8 9.6" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>開いて高速取得</span></td>
              <td class="cell-muted">2026/11/24 14:15</td>
              <td class="cell-muted">テキスト文書</td>
              <td class="cell-muted" style="text-align: right;">48 KB</td>
            </tr>
            <tr>
              <td><div class="cell-name"><svg width="20" height="20" viewBox="0 0 24 24" fill="none"><rect x="3" y="5" width="18" height="14" rx="2.5" stroke="#38BDF8" stroke-width="2"/><path d="M10 9.5L15 12L10 14.5V9.5Z" fill="#38BDF8"/></svg>紹介動画_マスター.mp4</div></td>
              <td><span class="cell-status status-cloud"><svg width="17" height="17" viewBox="0 0 24 24" fill="none"><path d="M6.5 18H17.5C19.4 18 21 16.4 21 14.5C21 12.7 19.6 11.2 17.8 11C17.2 7.6 14.2 5 10.6 5C6.8 5 3.7 8 3.6 11.8C2.1 12.4 1 13.8 1 15.5C1 17 2.2 18 3.8 18H6.5Z" stroke="currentColor" stroke-width="2"/></svg>クラウド上</span></td>
              <td class="cell-muted">2026/11/20 09:40</td>
              <td class="cell-muted">MP4 ファイル</td>
              <td class="cell-muted" style="text-align: right;">3.62 GB</td>
            </tr>
            <tr>
              <td><div class="cell-name"><svg width="20" height="20" viewBox="0 0 24 24" fill="none"><rect x="3" y="4" width="18" height="16" rx="2.5" stroke="#34D399" stroke-width="2"/><circle cx="8.5" cy="9" r="1.5" fill="#34D399"/><path d="M4 17L9 12L13 16L16 13L20 17" stroke="#34D399" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>キービジュアル_案A.png</div></td>
              <td><span class="cell-status status-cloud"><svg width="17" height="17" viewBox="0 0 24 24" fill="none"><path d="M6.5 18H17.5C19.4 18 21 16.4 21 14.5C21 12.7 19.6 11.2 17.8 11C17.2 7.6 14.2 5 10.6 5C6.8 5 3.7 8 3.6 11.8C2.1 12.4 1 13.8 1 15.5C1 17 2.2 18 3.8 18H6.5Z" stroke="currentColor" stroke-width="2"/></svg>クラウド上</span></td>
              <td class="cell-muted">2026/11/22 16:45</td>
              <td class="cell-muted">PNG ファイル</td>
              <td class="cell-muted" style="text-align: right;">18.4 MB</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>
  </div>

  <div class="s2-benefit-row">
    <div class="glass-panel benefit-card">
      <div class="benefit-bar emerald"></div>
      <div>
        <div class="benefit-title">追加ドライバー不要・すぐ使える</div>
        <div class="benefit-desc">開いたファイルだけ高速取得、PC の空き容量を圧迫しない</div>
      </div>
    </div>
    <div class="glass-panel benefit-card">
      <div class="benefit-bar cyan"></div>
      <div>
        <div class="benefit-title">公式デスクトップアプリの数十GBキャッシュ肥大化なし</div>
        <div class="benefit-desc">エクスプローラーから普段どおりのフォルダー感覚でそのまま操作</div>
      </div>
    </div>
  </div>
</div>
""";

        var html = BuildShowcaseHtmlShell(
            headlineLine1Html: "公式アプリのキャッシュ肥大化を解消！",
            headlineLine2Html: """いつものエクスプローラーで<span class="hl">普通のフォルダー感覚で操作</span>""",
            headlineFontPx: 52,
            extraCss: extraCss,
            stageInnerHtml: stageHtml);

        RenderHtmlSlideToOpaquePng(edgePath, html, outputPath, tempWorkDir, "slide2");
    }

    private void RenderShowcase3MultiAccountDrives(string outputPath, SampleLocale sample, string officialIconDataUri, string edgePath, string tempWorkDir)
    {
        var (_, workDrive, workSyncFolder, workDriveFolder, _) = SetupShowcaseTwoDrives("s3", sample);
        using var workProvider = new CloudFilesProvider(workSyncFolder, new LocalFolderPassthroughBackend(workDriveFolder));

        var window = NewWindow(workDrive.Id, workProvider, ThemeMode.Dark);
        BitmapSource croppedPane;
        const double logicalW = 860;
        try
        {
            var page = window.BuildPageForTesting(CryptDriveWindow.Page.Vaults, logicalW);
            page.Measure(new Size(logicalW - CryptDriveWindow.NavigationWidth, double.PositiveInfinity));
            var contentH = Math.Ceiling(page.DesiredSize.Height);
            var logicalH = Math.Clamp(contentH + CryptDriveWindow.HeaderHeight + 28, 540, 780);
            var fullShot = ShotAtScale((FrameworkElement)window.Content, logicalW, logicalH, scale: 2.5);

            // Crop cleanly around both connected Google account drive cards with symmetrical padding and zero mid-line cut
            var cropX = CryptDriveWindow.NavigationWidth + 6;
            var cropY = CryptDriveWindow.HeaderHeight + 100;
            var paneW = logicalW - cropX - 6;
            var paneH = Math.Min(logicalH - cropY - 18, Math.Max(360, contentH - 102));
            croppedPane = CropFraction(fullShot, cropX / logicalW, cropY / logicalH, paneW / logicalW, paneH / logicalH);
        }
        finally
        {
            window.AllowClose = true;
            window.Close();
        }

        var drivesUri = ToPngDataUri(croppedPane);

        const string extraCss = """
.s3-layout {
  display: grid;
  grid-template-columns: 1.48fr 1fr;
  gap: 32px;
  align-items: center;
  height: 100%;
}

.s3-main-frame {
  width: 100%;
}

.s3-side-stack {
  display: flex;
  flex-direction: column;
  gap: 20px;
}

.quota-panel {
  padding: 26px 26px 24px 26px;
  display: flex;
  flex-direction: column;
  gap: 22px;
}

.quota-heading {
  display: flex;
  align-items: center;
  gap: 12px;
  font-size: 21px;
  font-weight: 700;
  color: #F8FAFC;
  padding-bottom: 14px;
  border-bottom: 1px solid rgba(148, 163, 184, 0.16);
}

.quota-heading img {
  width: 28px;
  height: 28px;
}

.account-quota {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.acct-top {
  display: flex;
  justify-content: space-between;
  align-items: baseline;
  gap: 10px;
}

.acct-name {
  font-size: 18px;
  font-weight: 700;
  color: #F8FAFC;
}

.acct-state {
  font-size: 14px;
  font-weight: 700;
  color: #34D399;
}

.acct-email {
  font-size: 15px;
  font-weight: 500;
  color: #94A3B8;
}

.quota-track {
  height: 10px;
  border-radius: 99px;
  background: rgba(30, 58, 95, 0.9);
  overflow: hidden;
  margin-top: 2px;
}

.quota-fill-1 {
  width: 16%;
  height: 100%;
  border-radius: 99px;
  background: linear-gradient(90deg, #0EA5E9 0%, #38BDF8 100%);
}

.quota-fill-2 {
  width: 28%;
  height: 100%;
  border-radius: 99px;
  background: linear-gradient(90deg, #10B981 0%, #34D399 100%);
}

.acct-usage {
  display: flex;
  justify-content: space-between;
  font-size: 14px;
  font-weight: 500;
  color: #BAE6FD;
}

.acct-divider {
  height: 1px;
  background: rgba(148, 163, 184, 0.14);
}

.s3-summary-card {
  padding: 22px 26px;
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.summary-row {
  display: flex;
  align-items: center;
  gap: 12px;
  font-size: 17px;
  font-weight: 700;
  color: #E2E8F0;
}

.summary-dot {
  width: 8px;
  height: 8px;
  border-radius: 99px;
  background: #38BDF8;
  flex-shrink: 0;
}
""";

        var stageHtml = $$"""
<div class="s3-layout">
  <div class="wpf-frame s3-main-frame">
    <img src="{{drivesUri}}" alt="PlainDrive 複数アカウント同時接続画面">
  </div>

  <div class="s3-side-stack">
    <div class="glass-panel quota-panel">
      <div class="quota-heading">
        <img src="{{officialIconDataUri}}" alt="">
        <span>Google ドライブ容量をひと目で把握</span>
      </div>

      <div class="account-quota">
        <div class="acct-top">
          <div class="acct-name">マイドライブ</div>
          <div class="acct-state">● 接続中 (Z:)</div>
        </div>
        <div class="acct-email">sato.yuki@example.com</div>
        <div class="quota-track"><div class="quota-fill-1"></div></div>
        <div class="acct-usage">
          <span>312 GB 使用中</span>
          <span>空き 1.69 TB / 2.00 TB</span>
        </div>
      </div>

      <div class="acct-divider"></div>

      <div class="account-quota">
        <div class="acct-top">
          <div class="acct-name">マイドライブ (仕事用)</div>
          <div class="acct-state">● 接続中 (エクスプローラー)</div>
        </div>
        <div class="acct-email">work@example.com</div>
        <div class="quota-track"><div class="quota-fill-2"></div></div>
        <div class="acct-usage">
          <span>280 GB 使用中</span>
          <span>空き 720 GB / 1.00 TB</span>
        </div>
      </div>
    </div>

    <div class="glass-panel s3-summary-card">
      <div class="summary-row"><span class="summary-dot"></span><span>個人用・仕事用を同時に並べてファイル操作</span></div>
      <div class="summary-row"><span class="summary-dot"></span><span>ブラウザーでのアカウント再ログイン切替なし</span></div>
      <div class="summary-row"><span class="summary-dot"></span><span>1 アカウント = マイドライブ全体を常時接続</span></div>
    </div>
  </div>
</div>
""";

        var html = BuildShowcaseHtmlShell(
            headlineLine1Html: "面倒なログイン切替はもう不要！",
            headlineLine2Html: """個人用も仕事用も <span class="hl">1 画面にまとめて同時接続</span>""",
            headlineFontPx: 54,
            extraCss: extraCss,
            stageInnerHtml: stageHtml);

        RenderHtmlSlideToOpaquePng(edgePath, html, outputPath, tempWorkDir, "slide3");
    }

    private void RenderShowcase4VirtualUsbDrive(string outputPath, SampleLocale sample, string officialIconDataUri, string edgePath, string tempWorkDir)
    {
        var (myDrive, workDrive, workSyncFolder, workDriveFolder, _) = SetupShowcaseTwoDrives("s4", sample);
        using var workProvider = new CloudFilesProvider(workSyncFolder, new LocalFolderPassthroughBackend(workDriveFolder));

        // Genuine 2x dark-mode PlainDrive drive settings card showing 仮想 USB ドライブとしてマウント ON (ドライブ文字: Z:)
        var window = NewWindow(workDrive.Id, workProvider, ThemeMode.Dark);
        BitmapSource settingsCropped;
        try
        {
            window.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
            var dialog = window.BuildVaultSettingsWindow(myDrive.Id)!;
            try
            {
                dialog.ThemeMode = ThemeMode.Dark;
                UseLanguage(dialog);
                var content = (FrameworkElement)dialog.Content;
                foreach (var btn in LogicalDescendants(content).OfType<Button>().Where(b => b.IsDefault))
                    btn.Style = (Style)window.FindResource("AccentButtonStyle");
                foreach (var combo in LogicalDescendants(content).OfType<ComboBox>())
                {
                    if (combo.SelectedItem is ComboBoxItem { Content: FrameworkElement chosen })
                    {
                        chosen.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        chosen.Arrange(new Rect(chosen.DesiredSize));
                        var idx = combo.SelectedIndex;
                        combo.SelectedIndex = -1;
                        combo.SelectedIndex = idx;
                    }
                }
                var fullW = dialog.Width;
                content.Measure(new Size(fullW, double.PositiveInfinity));
                var fullH = Math.Ceiling(content.DesiredSize.Height);
                var fullShot = ShotAtScale(content, fullW, fullH, scale: 2.5);

                var (topY, botY) = FindShowcaseUsbSettingsRange(content, fullH);
                var cropH = Math.Max(160, botY - topY);
                settingsCropped = CropFraction(fullShot, 0, topY / fullH, 1.0, cropH / fullH);
            }
            finally
            {
                window.CloseVaultSettingsForTesting();
            }
        }
        finally
        {
            window.AllowClose = true;
            window.Close();
        }

        var settingsUri = ToPngDataUri(settingsCropped);

        const string extraCss = """
.s4-layout {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 32px;
  align-items: center;
  height: 100%;
}

.pc-window {
  border-radius: 16px;
  overflow: hidden;
  background: #1B1F27;
  border: 1.5px solid rgba(56, 189, 248, 0.36);
  box-shadow: 0 28px 66px rgba(1, 7, 16, 0.72);
  padding: 28px 28px 24px 28px;
  display: flex;
  flex-direction: column;
  gap: 22px;
}

.pc-win-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding-bottom: 16px;
  border-bottom: 1px solid rgba(255, 255, 255, 0.08);
}

.pc-win-crumb {
  display: flex;
  align-items: center;
  gap: 10px;
  font-size: 18px;
  font-weight: 700;
  color: #E2E8F0;
}

.pc-win-crumb span.sep {
  color: #64748B;
}

.pc-section-label {
  font-size: 15px;
  font-weight: 700;
  color: #94A3B8;
  margin-bottom: -8px;
}

.z-drive-tile {
  display: flex;
  align-items: center;
  gap: 22px;
  padding: 26px 24px;
  border-radius: 14px;
  background: linear-gradient(135deg, rgba(14, 165, 233, 0.22) 0%, rgba(11, 35, 62, 0.92) 100%);
  border: 2px solid #38BDF8;
  box-shadow: 0 14px 36px rgba(14, 165, 233, 0.22);
}

.z-icon-box {
  width: 88px;
  height: 88px;
  border-radius: 16px;
  background: rgba(7, 36, 68, 0.9);
  border: 1px solid rgba(125, 211, 252, 0.35);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.z-icon-box img {
  width: 66px;
  height: 66px;
}

.z-info {
  flex: 1;
  min-width: 0;
}

.z-title {
  font-size: 30px;
  font-weight: 900;
  color: #FFFFFF;
  letter-spacing: -0.02em;
}

.z-bar-track {
  height: 16px;
  border-radius: 6px;
  background: #173454;
  overflow: hidden;
  margin: 14px 0 10px 0;
}

.z-bar-fill {
  width: 15.6%;
  height: 100%;
  border-radius: 6px 0 0 6px;
  background: linear-gradient(90deg, #0EA5E9 0%, #38BDF8 100%);
}

.z-space {
  font-size: 18px;
  font-weight: 700;
  color: #BAE6FD;
}

.c-drive-tile {
  display: flex;
  align-items: center;
  gap: 18px;
  padding: 18px 20px;
  border-radius: 12px;
  background: rgba(255, 255, 255, 0.04);
  border: 1px solid rgba(255, 255, 255, 0.08);
}

.c-drive-info {
  flex: 1;
}

.c-drive-title {
  font-size: 17px;
  font-weight: 700;
  color: #CBD5E1;
}

.c-bar-track {
  height: 10px;
  border-radius: 5px;
  background: rgba(255, 255, 255, 0.1);
  overflow: hidden;
  margin: 8px 0 6px 0;
}

.c-bar-fill {
  width: 25%;
  height: 100%;
  background: #64748B;
}

.c-drive-sub {
  font-size: 14px;
  font-weight: 500;
  color: #94A3B8;
}

.s4-right-col {
  display: flex;
  flex-direction: column;
  gap: 20px;
}

.s4-settings-caption {
  padding: 20px 24px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.s4-cap-title {
  font-size: 21px;
  font-weight: 700;
  color: #F8FAFC;
  letter-spacing: -0.02em;
}

.s4-cap-desc {
  font-size: 16px;
  font-weight: 500;
  color: #BAE6FD;
  line-height: 1.5;
}

.s4-dokan-note {
  font-size: 14px;
  font-weight: 500;
  color: #94A3B8;
  margin-top: 2px;
}
""";

        var stageHtml = $$"""
<div class="s4-layout">
  <div class="pc-window">
    <div class="pc-win-head">
      <div class="pc-win-crumb">
        <svg width="22" height="22" viewBox="0 0 24 24" fill="none"><rect x="3" y="4" width="18" height="12" rx="2" stroke="#38BDF8" stroke-width="2"/><path d="M8 20H16M12 16V20" stroke="#7DD3FC" stroke-width="2" stroke-linecap="round"/></svg>
        <span>PC</span>
        <span class="sep">›</span>
        <span>デバイスとドライブ</span>
      </div>
    </div>

    <div class="pc-section-label">デバイスとドライブ (2)</div>

    <div class="z-drive-tile">
      <div class="z-icon-box">
        <img src="{{officialIconDataUri}}" alt="PlainDrive Z:">
      </div>
      <div class="z-info">
        <div class="z-title">マイドライブ (Z:)</div>
        <div class="z-bar-track"><div class="z-bar-fill"></div></div>
        <div class="z-space">空き領域 1.69 TB / 2.00 TB</div>
      </div>
    </div>

    <div class="c-drive-tile">
      <svg width="42" height="42" viewBox="0 0 24 24" fill="none">
        <rect x="3" y="6" width="18" height="12" rx="2" stroke="#94A3B8" stroke-width="1.8"/>
        <circle cx="17" cy="14" r="1.2" fill="#94A3B8"/>
        <path d="M6 14H12" stroke="#94A3B8" stroke-width="1.8" stroke-linecap="round"/>
      </svg>
      <div class="c-drive-info">
        <div class="c-drive-title">ローカル ディスク (C:)</div>
        <div class="c-bar-track"><div class="c-bar-fill"></div></div>
        <div class="c-drive-sub">空き領域 382 GB / 512 GB（大容量ファイルもローカル容量を圧迫しない）</div>
      </div>
    </div>

    <div class="s4-dokan-note">※ Dokan ドライバー追加導入時</div>
  </div>

  <div class="s4-right-col">
    <div class="wpf-frame">
      <img src="{{settingsUri}}" alt="仮想 USB ドライブ設定">
    </div>
    <div class="glass-panel s4-settings-caption">
      <div class="s4-cap-title">ドライブ文字（D:〜Z:）を自由に割り当て</div>
      <div class="s4-cap-desc">動画編集ソフトや写真ビューアーからも、外付け USB ドライブと同じ感覚で Google ドライブ上の大容量データへそのままアクセス</div>
    </div>
  </div>
</div>
""";

        var html = BuildShowcaseHtmlShell(
            headlineLine1Html: "大容量の動画や素材データも、",
            headlineLine2Html: """Google ドライブを <span class="hl">USB ドライブみたいに使う！</span>""",
            headlineFontPx: 54,
            extraCss: extraCss,
            stageInnerHtml: stageHtml);

        RenderHtmlSlideToOpaquePng(edgePath, html, outputPath, tempWorkDir, "slide4");
    }

    private void RenderShowcase5OneTimeBuyDemo(string outputPath, SampleLocale sample, string officialIconDataUri, string edgePath, string tempWorkDir)
    {
        // Genuine 2x dark-mode TrayFlyoutWindow showing live storage quota (312 GB / 2.00 TB) & recent uploads
        var (myDrive, workDrive, workSyncFolder, workDriveFolder, _) = SetupShowcaseTwoDrives("s5-flyout", sample);
        using var workProvider = new CloudFilesProvider(workSyncFolder, new LocalFolderPassthroughBackend(workDriveFolder));
        var (flyoutBmp, _, _) = DrawShowcaseFlyoutAtScale(myDrive, workDrive, sample, workProvider, scale: 2.5);
        var flyoutUri = ToPngDataUri(flyoutBmp);

        const string extraCss = """
.s5-layout {
  display: grid;
  grid-template-columns: 1fr 484px;
  gap: 36px;
  align-items: center;
  height: 100%;
}

.s5-left {
  display: flex;
  flex-direction: column;
  gap: 20px;
}

.source-strip {
  padding: 24px 26px;
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.strip-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.strip-brand {
  display: flex;
  align-items: center;
  gap: 12px;
  font-size: 20px;
  font-weight: 700;
  color: #F8FAFC;
}

.strip-brand img {
  width: 28px;
  height: 28px;
}

.strip-note {
  font-size: 14px;
  font-weight: 700;
  color: #34D399;
}

.raw-files {
  display: grid;
  grid-template-columns: repeat(3, 1fr);
  gap: 14px;
}

.raw-file {
  padding: 15px 16px;
  border-radius: 12px;
  background: rgba(15, 39, 68, 0.85);
  border: 1px solid rgba(56, 189, 248, 0.28);
  display: flex;
  align-items: center;
  gap: 12px;
}

.raw-file-name {
  font-size: 16px;
  font-weight: 700;
  color: #F8FAFC;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.raw-file-type {
  font-size: 13.5px;
  font-weight: 500;
  color: #7DD3FC;
  margin-top: 2px;
}

.flow-connector {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  margin: 2px 0;
}

.flow-caption {
  font-size: 15px;
  font-weight: 700;
  color: #BAE6FD;
}

.device-grid {
  display: grid;
  grid-template-columns: repeat(3, 1fr);
  gap: 18px;
}

.device-card {
  padding: 24px 22px;
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.device-icon-wrap {
  width: 48px;
  height: 48px;
  border-radius: 12px;
  background: rgba(56, 189, 248, 0.14);
  border: 1px solid rgba(56, 189, 248, 0.3);
  color: #38BDF8;
  display: flex;
  align-items: center;
  justify-content: center;
}

.device-icon-wrap.emerald {
  background: rgba(16, 185, 129, 0.14);
  border-color: rgba(52, 211, 153, 0.32);
  color: #34D399;
}

.device-name {
  font-size: 20px;
  font-weight: 700;
  color: #F8FAFC;
}

.device-desc {
  font-size: 15px;
  font-weight: 500;
  color: #CBD5E1;
  line-height: 1.55;
}

.s5-flyout-col {
  display: flex;
  flex-direction: column;
  gap: 14px;
  align-items: stretch;
}

.s5-flyout-frame {
  width: 100%;
  border-color: rgba(56, 189, 248, 0.45);
}

.s5-flyout-caption {
  font-size: 15px;
  font-weight: 700;
  color: #BAE6FD;
  text-align: center;
}
""";

        var stageHtml = $$"""
<div class="s5-layout">
  <div class="s5-left">
    <div class="glass-panel source-strip">
      <div class="strip-head">
        <div class="strip-brand">
          <img src="{{officialIconDataUri}}" alt="PlainDrive">
          <span>PlainDrive から直接アップロード</span>
        </div>
        <div class="strip-note">独自形式への変換なし・そのまま保存</div>
      </div>

      <div class="raw-files">
        <div class="raw-file">
          <svg width="26" height="26" viewBox="0 0 24 24" fill="none"><rect x="3" y="5" width="18" height="14" rx="2.5" stroke="#38BDF8" stroke-width="2"/><path d="M10 9.5L15 12L10 14.5V9.5Z" fill="#38BDF8"/></svg>
          <div style="min-width:0;">
            <div class="raw-file-name">旅行の動画.mp4</div>
            <div class="raw-file-type">そのまま MP4 再生</div>
          </div>
        </div>
        <div class="raw-file">
          <svg width="26" height="26" viewBox="0 0 24 24" fill="none"><path d="M6 3H14L19 8V20H6V3Z" stroke="#7DD3FC" stroke-width="2" stroke-linejoin="round"/><path d="M9 13H15M9 16.5H13" stroke="#7DD3FC" stroke-width="1.8" stroke-linecap="round"/></svg>
          <div style="min-width:0;">
            <div class="raw-file-name">企画書_2026</div>
            <div class="raw-file-type">共有リンク対応</div>
          </div>
        </div>
        <div class="raw-file">
          <svg width="26" height="26" viewBox="0 0 24 24" fill="none"><rect x="3" y="4" width="18" height="16" rx="2.5" stroke="#34D399" stroke-width="2"/><circle cx="8.5" cy="9" r="1.5" fill="#34D399"/><path d="M4 17L9 12L13 16L16 13L20 17" stroke="#34D399" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>
          <div style="min-width:0;">
            <div class="raw-file-name">家族写真.jpg</div>
            <div class="raw-file-type">そのまま高画質閲覧</div>
          </div>
        </div>
      </div>
    </div>

    <div class="flow-connector">
      <div class="flow-caption">標準の Google ドライブ形式で保存されるため、専用アプリ不要でどこからでも開ける</div>
      <svg width="620" height="38" viewBox="0 0 620 38" fill="none">
        <path d="M310 2V16M310 16H104V32M310 16V32M310 16H516V32" stroke="#38BDF8" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"/>
        <path d="M98 26L104 33L110 26M304 26L310 33L316 26M510 26L516 33L522 26" stroke="#7DD3FC" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"/>
      </svg>
    </div>

    <div class="device-grid">
      <div class="glass-panel device-card">
        <div class="device-icon-wrap">
          <svg width="24" height="24" viewBox="0 0 24 24" fill="none"><rect x="6" y="2.5" width="12" height="19" rx="2.5" stroke="currentColor" stroke-width="2"/><path d="M10.5 18.5H13.5" stroke="currentColor" stroke-width="2" stroke-linecap="round"/></svg>
        </div>
        <div class="device-name">iPhone / iPad</div>
        <div class="device-desc">Google ドライブ公式アプリで写真や動画をそのまま再生・保存</div>
      </div>

      <div class="glass-panel device-card">
        <div class="device-icon-wrap emerald">
          <svg width="24" height="24" viewBox="0 0 24 24" fill="none"><rect x="6" y="2.5" width="12" height="19" rx="2.5" stroke="currentColor" stroke-width="2"/><circle cx="12" cy="18" r="1" fill="currentColor"/></svg>
        </div>
        <div class="device-name">Android</div>
        <div class="device-desc">外出先からスマホで即確認・他アプリへの送信もそのまま完結</div>
      </div>

      <div class="glass-panel device-card">
        <div class="device-icon-wrap">
          <svg width="24" height="24" viewBox="0 0 24 24" fill="none"><circle cx="12" cy="12" r="9" stroke="currentColor" stroke-width="2"/><path d="M3.5 12H20.5M12 3C14.5 5.6 15.8 8.7 15.8 12C15.8 15.3 14.5 18.4 12 21C9.5 18.4 8.2 15.3 8.2 12C8.2 8.7 9.5 5.6 12 3Z" stroke="currentColor" stroke-width="1.8"/></svg>
        </div>
        <div class="device-name">Web ブラウザー</div>
        <div class="device-desc">共有リンク発行や Google ドキュメント編集も通常どおり</div>
      </div>
    </div>
  </div>

  <div class="s5-flyout-col">
    <div class="wpf-frame s5-flyout-frame">
      <img src="{{flyoutUri}}" alt="PlainDrive トレイポップアップ（容量・履歴）">
    </div>
    <div class="s5-flyout-caption">タスクトレイから空き容量とアップロード履歴を即チェック</div>
  </div>
</div>
""";

        var html = BuildShowcaseHtmlShell(
            headlineLine1Html: "変換なしでそのまま保存するから、",
            headlineLine2Html: """<span class="hl">iPhone・Android・Web からもそのまま開ける！</span>""",
            headlineFontPx: 52,
            extraCss: extraCss,
            stageInnerHtml: stageHtml);

        RenderHtmlSlideToOpaquePng(edgePath, html, outputPath, tempWorkDir, "slide5");
    }

    private static (double TopY, double BottomY) FindShowcaseUsbSettingsRange(FrameworkElement root, double totalHeight)
    {
        foreach (var tb in LogicalDescendants(root).OfType<TextBlock>())
        {
            if ((tb.Text ?? "").Contains("仮想 USB ドライブとしてマウント", StringComparison.Ordinal))
            {
                DependencyObject? cur = tb;
                while (cur is not null)
                {
                    if (cur is Border b && b.CornerRadius.TopLeft > 0 && b.ActualHeight > 100)
                    {
                        var topPt = b.TranslatePoint(new Point(0, 0), root);
                        var botPt = b.TranslatePoint(new Point(0, b.ActualHeight), root);
                        if (botPt.Y > topPt.Y + 100)
                            return (Math.Max(0, Math.Round(topPt.Y - 3)), Math.Min(totalHeight, Math.Round(botPt.Y + 4)));
                    }
                    cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
                }
            }
        }
        return (Math.Round(totalHeight * 0.12), Math.Round(totalHeight * 0.72));
    }

    public void Dispose()
    {
        if (_root is null) return;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}

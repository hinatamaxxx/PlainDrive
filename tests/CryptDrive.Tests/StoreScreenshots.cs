#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Globalization;
using System.IO;
using System.Reflection;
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
public sealed class StoreScreenshots : IDisposable
{
    private const string FolderVariable = "PLAINDRIVE_STORE_SHOTS";
    private const string RootVariable = "PLAINDRIVE_STORE_SHOTS_ROOT";
    private const string LangsVariable = "PLAINDRIVE_STORE_SHOTS_LANGS";
    private const double Scale = 1.3;
    private static readonly Regex KanaRegex = new(@"[\u3040-\u30FF]", RegexOptions.Compiled);
    private string? _root;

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
                    CryptDriveWindow.SuppressAutoSetupPopupForTesting.Value = false;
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
        CryptDriveWindow.SuppressAutoSetupPopupForTesting.Value = true;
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

    public void Dispose()
    {
        if (_root is null) return;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}

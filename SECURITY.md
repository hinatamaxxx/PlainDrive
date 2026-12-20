# Security Policy / セキュリティポリシー

[日本語](#日本語) | [English](#english)

---

## 日本語

### サポート対象バージョン

セキュリティ修正は、Microsoft Store で配信中の **PlainDrive** 最新リリース系列に対して提供します。

| バージョン | サポート状況 |
| --- | --- |
| `1.0.x`（Microsoft Store 最新版） | サポート対象 |
| 上記以外の旧版 | サポート対象外 |

### 脆弱性の非公開報告窓口

未公開のセキュリティ脆弱性を発見された場合は、**公開 Issue や Pull Request には投稿せず**、GitHub 公式の **Private Vulnerability Reporting（非公開脆弱性報告窓口）** からご報告ください。

- **非公開報告フォーム**：https://github.com/hinatamaxxx/PlainDrive/security/advisories/new

ご報告の際は、可能な範囲で以下の情報をお知らせいただけると迅速に確認できます。

- 影響を受けるバージョンおよび Windows 11 ビルド番号
- 再現手順または概念実証（PoC）
- 想定される影響範囲（権限昇格、トークン漏洩、パストラバーサル等）

**報奨金プログラムに関する正直なご案内**：PlainDrive は個人開発者（**ひなたMAX@hinatamaxxx**）による独立プロジェクトであるため、金銭的なバグバウンティ（報奨金）制度は設けておりません。ただし、有効なご報告は迅速にトリアージ・修正対応を行い、ご希望があれば修正公開時にクレジットを記載いたします。

### 検証可能なセキュリティ設計と保護境界

PlainDrive は以下の設計により攻撃面と外部データ送信を最小化しています。

1. **開発者サーバーゼロ・テレメトリゼロ**
   - ファイル本体、OAuth トークン、アカウント情報、利用統計を開発者サーバーへ一切送信しません（セッションリプレイ・アクセス解析 SDK 不使用）。
   - すべてのクラウド通信は利用者の PC と Google 公式 API 間の直接 HTTPS 通信で完結します。
2. **Microsoft Store MSIX 配布・デジタル署名**
   - 実行ファイルは Microsoft Store の認定審査・自動マルウェア検査を通過し、Microsoft デジタル署名が付与された MSIX パッケージのみで公式配布します（未署名の野良 `.exe` インストーラーは配布しません）。
3. **OAuth ループバックおよびローカル境界保護**
   - **OAuth ループバック**：`127.0.0.1`（既定ポート `47821`）排他バインド＋暗号学的乱数（CSPRNG）による `state` 一致検証＋PKCE（`S256`）を実装しています。
   - **トークン保護**：OAuth リフレッシュ／アクセストークンは Windows DPAPI（現在ユーザー限定）で暗号化してローカル保存します。
   - **ネイティブ DLL 読み込み固定**：任意導入の `Dokan Library v2`（`dokan2.dll`）はアプリ配置フォルダーからの DLL ハイジャックを防ぐため Windows システムディレクトリ（`System32`）の絶対パスで固定読み込みします。
   - **マウント分離と起動ガード**：仮想ドライブは既定では `CurrentSession` オプションで現在ユーザーセッションに分離してマウントし（ドライブ設定でサンドボックス・バックグラウンド サービスからのアクセスを許可した場合を除く）、Google ドキュメント等の `.url` ショートカット起動時は安全な `https://` URL のみを許可します。
   - **匿名化ローカルログ**：診断ログは `AppLog.Redacted` によりトークンやファイル名・パス等の機密情報をマスクしたうえでローカルのみに保存し、自動送信は行いません。
4. **全ソースコード公開と継続的な自動セキュリティ監視**
   - GitHub 上で全ソースコードを公開しており、誰でも実装の検証・確認が可能です。
   - 公開リポジトリでは **GitHub Secret Scanning** および **Dependabot**（ビルド時の `NuGetAudit` を含む）による依存ライブラリの既知脆弱性（CVE）監視を運用しています。

### セキュリティ検証範囲と非暗号化設計に関する明記（景品表示法準拠）

- **外部有償監査の未実施**：GitHub での全ソースコード公開・Secret Scanning・Dependabot による監視を行っていますが、**外部セキュリティ診断会社による有償の手動ペネトレーションテスト／第三者監査は実施していません**。
- **非暗号化・生マウント専用**：PlainDrive は Google ドライブ上のファイルを暗号化せずそのままの形式（生ファイル）でマウントする設計です。クライアント側での AES-256 暗号化が必要な場合は、姉妹アプリの **CryptDrive** をご検討ください。

---

## English

### Supported Versions

Security updates are provided for the latest Microsoft Store release line of **PlainDrive**.

| Version | Supported |
| --- | --- |
| `1.0.x` (latest Microsoft Store release) | Supported |
| Older versions | Not supported |

### How to Report a Vulnerability Privately

If you discover an undisclosed security vulnerability, **please do not open a public GitHub issue or pull request**. Instead, report it privately via GitHub Private Vulnerability Reporting:

- **Private Vulnerability Reporting**: https://github.com/hinatamaxxx/PlainDrive/security/advisories/new

When submitting a report, please include as much of the following as practical:

- Affected PlainDrive version and Windows 11 build number
- Reproduction steps or proof of concept (PoC)
- Expected security impact (e.g., privilege escalation, token exposure, path traversal)

**Bug Bounty Disclosure**: PlainDrive is an independent solo-developer project by **hinatamaxxx** and does not offer a monetary bug bounty program. Valid security reports are triaged promptly and, if you wish, credited upon remediation.

### Verifiable Security Architecture & Boundaries

PlainDrive minimizes its attack surface and external data exposure through the following verifiable design choices:

1. **Zero Developer Servers / Zero Telemetry / Zero Session Replay**
   - No files, OAuth tokens, account metadata, or usage analytics are ever sent to developer servers.
   - All cloud traffic flows over direct HTTPS between the user's PC and official Google APIs.
2. **Microsoft Store MSIX Distribution**
   - Official binaries are distributed exclusively via Microsoft Store as MSIX packages that pass Microsoft Store certification and automated malware scanning and carry a Microsoft Store digital signature (no unsigned standalone `.exe` installers are distributed).
3. **OAuth & Local Security Boundaries**
   - **Loopback OAuth**: Exclusive `127.0.0.1` loopback binding (default port `47821`) with CSPRNG `state` validation and PKCE (`S256`).
   - **Local Token Protection**: OAuth tokens are encrypted locally using Windows DPAPI (current user scope).
   - **DLL Search Hardening**: Optional `Dokan Library v2` (`dokan2.dll`) is loaded via a `System32`-pinned absolute path to prevent DLL hijacking from the application directory.
   - **Session Isolation & Launch Guard**: Virtual drives mount with `CurrentSession` isolation by default (unless the user enables access for sandboxed tools and background services in drive settings), and `.url` shortcut launches are restricted to `https://` URLs only.
   - **Redacted Local-Only Logs**: Diagnostic logs are written locally only through `AppLog.Redacted`, masking tokens and sensitive paths, and are never uploaded automatically.
4. **Full Public Source Code & Automated Vulnerability Monitoring**
   - Full source code is published on GitHub for public code inspection.
   - The repository uses **GitHub Secret Scanning** and **Dependabot** CVE monitoring (alongside build-time `NuGetAudit`) to track dependency vulnerabilities.

### Honest Scope Disclosure

- **No Paid Third-Party Penetration Test**: While full source code is publicly inspectable on GitHub alongside GitHub Secret Scanning and Dependabot CVE monitoring, **a paid manual penetration test by an external third-party auditing firm has not been conducted**.
- **Raw (Non-Encrypted) Mount Design**: PlainDrive mounts Google Drive files directly in their raw, non-encrypted form so they remain directly accessible from the Google Drive web and mobile apps. If you need client-side AES-256 encryption, consider our sister app **CryptDrive**.

# EmuWarden

Windows で LDPlayer や MuMu を複数起動しても、EmuWarden は ADB の書き込みを端末ごとに排他制御し、手動操作を優先しながら、アイドル時の自動終了、LDPlayer のメモリ警告、MCP 経由の省トークンな UI ツリー取得と OCR に対応します。

[![MIT License](https://img.shields.io/badge/license-MIT-green)](LICENSE)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-blue)
[![GitHub Release](https://img.shields.io/github/v/release/Jiuhau/emuwarden)](https://github.com/Jiuhau/emuwarden/releases/latest)

[简体中文](README.md) | [English](README.en.md) | **日本語**

**PowerShell で一行インストール** · リポジトリのスクリプトを信頼できる場合に実行してください。既定は最新版で、末尾に `-Version <リリースタグ>` を追加して指定できます。`.zip.sha256` がない場合や不一致の場合は中止します。インストール時に ADB 接続が切れます。

```powershell
& ([scriptblock]::Create((Invoke-RestMethod https://raw.githubusercontent.com/Jiuhau/emuwarden/main/scripts/bootstrap.ps1)))
```

![任意で導入できる Agent Console の EmuWarden ページに、エミュレーターの占有状況と拒否された操作の履歴を表示した例です。](docs/images/console-page.png)

<sub>任意で導入できる Agent Console の EmuWarden ページに、エミュレーターの占有状況と拒否された操作の履歴を表示した例です。</sub>

## 主な機能

| 機能 | 動作 |
| --- | --- |
| ADB ゲートウェイと読み書きの制御 | `127.0.0.1:5037` で待ち受け、ローカルの ADB サーバー（15037 番ポート）に転送します。読み取りは並行実行し、書き込みはインスタンス単位で排他制御します。競合時は占有者とアイドル時間を返します。未知のコマンドは書き込みとして扱います。複数起動時の書き込みには `adb -s <シリアル番号>` を指定します。 |
| 手動操作の優先 | エミュレーター画面内で操作すると、AI のフォアグラウンド操作を 30 秒間停止します。吹き出しまたはトレイから手動操作の継続と解除を選択できます。停止中や手動操作中は強制終了や再起動の要求も拒否します。 |
| MCP ツール | `status` で状態確認、`power` で電源制御、`acquire` で占有、`release` で解放、`read` で画面取得、文字認識、指定文字列の表示待ちを行います。 `app` でアプリとクリップボードを管理します。 |
| 自動終了 | 既定では無操作が 5 分続くと終了します。最後の 60 秒間はキャンセルできます。読み書き、解析ツールの動作、手動操作、リモート接続は稼働として扱います。手動操作の継続中は計時を停止します。 |
| メモリ警告 | LDPlayer の仮想マシンのプライベートメモリが 6 GiB を超えると、占有中の AI に通知し、その後は 1 GiB 増えるごとに再通知します。しきい値は変更可能で、警告による再起動は行いません。 |

- `read(device="ld:0", mode="ui_tree", fallback="ocr")` — 端末の画面座標で要素とタップ位置を返します。文字、説明、ID、クラス、中心点が入る領域で絞り込めます。ゲームなどで要素がない場合は OCR に切り替えられます。
- `app(device="ld:0", action="foreground")` — 前面のアプリとサードパーティ製パッケージを確認し、パッケージ名で起動、強制停止、データ消去、削除、絶対パスで APK をインストールできます。クリップボードは OS の `cmd clipboard` 対応が必要です。書き込みは排他制御され、手動操作が優先されます。データ消去と削除でデータが失われます。
  - `foreground`, `list`, `clipboard_get`, `clipboard_set(text)`
  - `launch(package)`, `force_stop(package)`, `clear(package)`, `uninstall(package)`, `install(apk)`

## 関連プロジェクト

| プロジェクト | 役割 |
| --- | --- |
| [agent-console](https://github.com/jiuhau/agent-console) | エージェントのタスクとプラグインを管理し、エミュレーターの状態を表示します。 |
| [herdwarden](https://github.com/jiuhau/herdwarden) | Herdr のウィンドウとタスクの割り当てを管理し、ウィンドウ名とタスク情報を提供します。 |
| [emuwarden](https://github.com/jiuhau/emuwarden) | 単独で動作し、エミュレーターのアクセスと電源を管理します。 |

## インストールと検証

64 ビット版 Windows 10/11 と LDPlayer 9 または MuMu 12 に対応します。ランタイムと Python を同梱し、オフラインでインストールできます。実行ファイルは未署名です。

1. [最新リリース](https://github.com/Jiuhau/emuwarden/releases/latest)から `emuwarden-<バージョン>.zip` をダウンロードします。
2. ダウンロード先で、バージョンを実際の値に置き換えて次の PowerShell コマンドを実行します。

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath ".\emuwarden-<バージョン>.zip"
   ```

3. ハッシュ値全体を該当リリースの SHA-256 と照合し、一致しない場合はインストールを中止します。
4. 展開先で `install.cmd` を実行します。インストール後に自動起動して 5037 番ポートを引き継ぐため、実行中の ADB セッションは切断されます。

- 既定のインストール先 `%LOCALAPPDATA%\Programs\EmuWarden`
- データディレクトリ `%LOCALAPPDATA%\EmuWarden`

## 使用方法と保守

`adb` を直接使用できます。トレイメニューで自動起動、自動終了、占有の強制解除を操作できます。吹き出しに占有者と操作内容を表示します。 暗黙の占有は、占有者からのコマンドが 10 分間ないと解除されます。明示的な占有はハートビートで維持します。緊急更新時は `priority="update"` で優先使用を要求できます。

インストール先で次のコマンドを実行して MCP サーバー `emuwarden` を登録し、クライアントを再起動します。他のクライアントでは `claude` を `codex` または `agy` に置き換えます。Kimi では生成された JSON を手動で貼り付けます。

```cmd
mcp-clients.cmd register claude
```

自動検出に失敗すると 5037 番ポートは引き継ぎません。データディレクトリの `config.json` に `LdPlayerDir` または `MuMuDir` を設定し、`EmuWarden.exe` を再起動します。ADB のバージョンが競合する場合はエミュレーター付属の `adb.exe` を使用します。

インストール先は `install.cmd --root <ディレクトリ>` で指定できます。更新に失敗すると以前のバージョンに戻ります。

更新時は `install.cmd` を再実行すると設定と記録が保持されます。インストール先の `doctor.cmd` は読み取り専用の診断を実行します。`uninstall.cmd` で削除対象を確認し、`uninstall.cmd --yes` で削除します。データの削除には `--remove-data` を追加します。手動で登録した MCP 設定は別途削除します。

## 安全上の範囲

EmuWarden は誤操作を防ぐためのツールです。厳密な隔離には別アカウントまたは仮想マシンを使用してください。本プロジェクトは各メーカーから独立しており、エミュレーターや AI クライアントの更新により互換性が変わる場合があります。

### 制限事項

- ゲートウェイが制御するのは管理対象のエミュレーターへの書き込みです。実機や識別できない端末への要求はそのまま転送します。制御の一時停止、ゲートウェイの無効化、ポート競合時は書き込みを保護できません。
- `adb forward`、`reverse`、`tcp:`、`localabstract:`、`jdwp:` の通信経路は読み取りとして許可し、開設者のみ記録します。経路内のコマンドによる端末の変更は可能です。
- メーカーのコマンド、15037 番またはエミュレーターのポートへの直接接続、別の ADB サーバーはゲートウェイを経由しません。確認間隔はそれぞれ 50 ミリ秒、2 秒、30 秒のため、短時間の操作は記録されない場合があります。起動時に一部の ADB 接続先の異常を通知します。
- デスクトップの模擬入力は記録と警告のみ行います。リモート操作ソフトの稼働中は手動入力として扱います。ウィンドウメッセージによる直接のクリックは検出できません。

## データとプライバシー

通信はローカルのループバックに限定し、テレメトリーや自動更新はありません。要求された画面画像と OCR の結果は AI クライアントが処理します。

プロセス一覧、コマンドライン、ローカル接続、Claude Code のセッション状態を読み取ります。モデル名の表示には 4 種類のクライアントのローカルツール呼び出し記録をメモリ内で処理します。Herdr と Herdwarden からウィンドウとタスク情報を取得することもできます。

マウスとキーボードのグローバルフックで画面内の入力を検出し、キー入力の内容は記録しません。ログ、占有状態、イベント記録にはウィンドウ名、タスク説明、操作種別を保存します。コマンド全文は保存しません。

## ドキュメント

[インストール](install.md) · [AI クライアント](docs/ai-clients.md) · [使用方法](docs/usage.md) · [設定](docs/configuration.md) · [保守](docs/maintenance.md) · [インターフェース](docs/interface.md) · [開発](docs/development.md)

[貢献ガイド](https://github.com/Jiuhau/emuwarden/blob/main/CONTRIBUTING.md) · [変更履歴](https://github.com/Jiuhau/emuwarden/blob/main/CHANGELOG.md) · [セキュリティ報告](https://github.com/Jiuhau/emuwarden/blob/main/SECURITY.md)

ライセンス [MIT](LICENSE)。

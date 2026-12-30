# Trrent

外部の BitTorrent ライブラリやサードパーティ製 NuGet パッケージを一切使用しない（本番バイナリは **.NET 10 標準ライブラリのみ** で完結）、100% 自前実装のネイティブ Windows デスクトップ BitTorrent クライアントです。

テレメトリ・広告・暗号資産ウォレット・WebView2 の肥大化を完全に排除し、高い透明性とパフォーマンス、細かなチューニング機能を提供します。

## 主な特徴

- **外部ライブラリゼロ（100% 自前実装）**: `Trrent.Core` / `Trrent.App` ともにサードパーティ製 NuGet 依存 0 件。
- **uTorrent Web 設定引き継ぎ（読み取り専用）**: `%APPDATA%\uTorrent Web\settings.dat` および `.ses_state` から保存先、ディスクキャッシュ、帯域/接続設定、DHT 全 18 パラメータを安全にインポート。広告・アナリティクス・ウォレット系キーは自動で除外。
- **強力なセキュリティ & プライバシー**:
  - **MSE / PE ピア暗号化強制**（768-bit Diffie-Hellman + SHA-1 + RC4 を自前実装、`Forced` / `Preferred` / `Plaintext`）
  - **匿名モード**（Peer ID ランダム化、BEP 10 クライアント識別子非送信）
  - **VPN / ネットワークインターフェース固定 & リアルタイム Kill-Switch**（TCP リスナー / ピア / UDP DHT / HTTP・UDP トラッカー全ソケットを強制バインド、NIC 切断時に即座に全通信を遮断）
  - **リアルタイム・セキュリティ監査ログ**（全通信を可視化）
- **高性能 & 詳細チューニング**:
  - 対応プロトコル: BEP 3 / BEP 5 (Mainline DHT) / BEP 6 (Fast) / BEP 9 & 10 (Magnet メタデータ取得) / BEP 11 (`ut_pex`) / BEP 15 (UDP トラッカー) / MSE・PE
  - 容量設定可能な **LRU RAM ディスクキャッシュ** + 非同期 `RandomAccess` I/O
  - Rarest-First / シーケンシャルダウンロード / End-Game モード / ファイル単位優先度 (`Skip` / `Low` / `Normal` / `High`)
  - 7曜日 × 24時間 **帯域スケジューラ** & トレント個別速度制限
  - システムトレイ常駐、`.torrent` ドラッグ＆ドロップ、ピース取得マップ可視化

## ビルド・テスト方法

必要環境: Windows 10/11 + [.NET 10 SDK](https://dotnet.microsoft.com/)

```powershell
# ビルド & 自動テスト（単体テスト + MSE強制暗号化 E2E 転送テスト）
dotnet test Trrent.sln -c Release

# アプリ本体のみビルド
dotnet build src/Trrent.App/Trrent.App.csproj -c Release
```

## インストーラのビルド

```powershell
.\installer\build-installer.ps1
```

`installer\output\TrrentSetup.exe` が生成されます（デスクトップ/スタートメニューショートカット、`.torrent` & `magnet:` 関連付け、Windows「インストールされているアプリ」からのアンインストールに対応）。

## ライセンス

MIT License

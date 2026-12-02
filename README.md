# YMM4 Fast Video Encoder

**YMM4 Fast Video Encoder** は、**YukkuriMovieMaker4**（以下、YMM4）の動画出力を高速化するプラグインです。

> [!IMPORTANT]
> 開発中です。

## 動作確認済みバージョン

- YukkuriMovieMaker v4.58.0.0
- YukkuriMovieMaker v4.58.0.0 Lite

## インストール手順

1. 本リポジトリのリリースページから **`YMM4FastVideoEncoder.ymme`** をダウンロードします。
2. ダウンロードした **`YMM4FastVideoEncoder.ymme`** を実行します。
3. 画面に表示される指示に従ってインストールを進めてください。
4. インストール完了後、YMM4 を起動し、プラグインとして認識されれば導入は完了です。

## 使い方

WIP

## トラブルシューティング

### プラグインが読み込まれていない場合

- YukkuriMovieMaker のバージョンが、動作確認済みバージョン以降か確認してください。
- `user\plugin\YMM4FastVideoEncoder\` に `YMM4FastVideoEncoder.Core.dll` が配置されているか確認してください。
- 旧バージョンの DLL が同じフォルダに残っていると二重に読み込まれます。不要な DLL は削除してください。
- インストール時にエラーが発生していなかったか確認してください。
- 必要に応じて YMM4 を再起動してください。

## 開発・貢献について

- 不具合報告、質問、機能要望、仕様に関する相談は **GitHub Issues** にて受け付けています。
- プルリクエストを送る前に、必ず Issue を作成してください。

詳細は [`CONTRIBUTING.md`](CONTRIBUTING.md) を参照してください。

### ビルド

Visual Studio の「C++ によるデスクトップ開発」ワークロードが必要です。  
環境変数 `YMM4_PATH` に YMM4 のインストールフォルダを設定してから、Visual Studio の MSBuild でビルドします。

```bash
msbuild YMM4FastVideoEncoder.sln -restore -p:Configuration=Release
```

ビルド後、プラグインは `%YMM4_PATH%\user\plugin\YMM4FastVideoEncoder\` へ自動配置されます。

## ライセンス

[MIT LICENSE](LICENSE)

このソフトウェアを無制限で使用することができます  
商用、非商用、改変、再配布なども許可されます  
ただし、著作権表示と英語のライセンス全文を目に留まる場所に配置してください  
このソフトウェアの使用によって発生したいかなる損害にも責任を負いません

## 謝辞

- 並列描画などの手法は [YMM4_FastExport](https://github.com/omi-key/YMM4_FastExport) を参考にしています。
- 速度の比較では [YMM4_NVEncPlugin](https://github.com/tarutaru247/YMM4_NVEncPlugin) と [YMM4_AMF_Plugin](https://github.com/disnana/YMM4_AMF_Plugin) を基準にしています。

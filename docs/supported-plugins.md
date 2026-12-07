# 並列描画対応プラグイン一覧

ゆっくりMovieMaker4（以下、YMM4）向けに公開されている外部プラグインのうち、**YMM4 Fast Video Encoder** で並列描画（マルチワーカー）の対象としているプラグインの一覧です。

- カテゴリ分けは [饅頭遣いのおもちゃ箱（YMM4 プラグイン一覧）](https://manjubox.net/ymm4/#プラグイン) に合わせています。
- **この一覧に載っていないプラグインでも、通常どおり書き出しできます。** 未掲載のプラグインが使われている区間は安全のため自動で 1 つの描画担当にまとめて処理され、それ以外の区間は並列で描画されます。
- プラグインのアップデートで内部実装が変わった場合、並列描画の対象から外すことがあります。不具合を見つけた場合は GitHub Issues からお知らせください。

## カテゴリ別の対応状況

| カテゴリ | 並列描画の扱い | 対応件数 |
| --- | --- | ---: |
| [映像エフェクト](#映像エフェクト) | 動作確認済みプラグインのみ並列描画（それ以外は単一描画） | 70 件 |
| 音声エフェクト | 映像の並列描画に影響なし（制限対象外） | - |
| 音声合成 | 映像の並列描画に影響なし（制限対象外） | - |
| 動画出力 | 映像の並列描画に影響なし（制限対象外） | - |
| 動画読み込み | 実装形態により判定対象外（未検証） | - |
| 音声読み込み | 映像の並列描画に影響なし（制限対象外） | - |
| 画像読み込み | 実装形態により判定対象外（未検証） | - |
| 場面切り替え | 実装形態により単一描画または対象外（未検証） | 0 件 |
| [図形](#図形) | 動作確認済みプラグインのみ並列描画（それ以外は単一描画） | 1 件 |
| [立ち絵](#立ち絵) | 安全のため単一描画 | 0 件 |
| ツール | 映像の並列描画に影響なし（制限対象外） | - |
| テキスト補完 | 映像の並列描画に影響なし（制限対象外） | - |
| [模様](#模様) | 未検証（該当区間は単一描画） | 0 件 |
| 文字起こし | 映像の並列描画に影響なし（制限対象外） | - |
| 波形 | 実装形態により単一描画または対象外（未検証） | 0 件 |
| その他 | 映像の並列描画に影響なし（制限対象外） | - |

## 映像エフェクト

| プラグイン名 | 作者 | 対象アセンブリ | 備考 |
| --- | --- | --- | --- |
| [3D画像ループ](https://github.com/tetra-te/ImageLoop3D) | てとら | `ImageLoop3D` |  |
| [ClipMotionPlugin](https://drive.google.com/file/d/1wGpiJmO9_4QEhojZhv0JqD1Gz2k0kycO/view) | Ambrose Starlit | `ClipMotionPlugin` |  |
| [ColorRamp](https://github.com/panko200/ColorRamp) | イヤホンᖰ ᖳ | `ColorRamp` |  |
| [CuboidTransform](https://github.com/panko200/CuboidTransform) | イヤホンᖰ ᖳ | `CuboidTransform` |  |
| [I_DistortChroma](https://github.com/panko200/I_DistortChroma) | イヤホンᖰ ᖳ | `I_DistortChroma` |  |
| [Indicator](https://github.com/tetra-te/Indicator) | てとら | `Indicator` |  |
| [LayerCanvasYMMEffectsPlugin](https://drive.google.com/file/d/1SjEIl3CdgoqR5HhrX05D8yUiNNo9TB-M/view) | Ambrose Starlit | `LayerCanvasYMMEffectsPlugin` |  |
| [Lightweightoutline](https://github.com/panko200/Lightweightoutline) | イヤホンᖰ ᖳ | `Lightweightoutline` |  |
| [Modulator](https://github.com/NA-JPBrew/Modulator) | aiubr | `Modulator` |  |
| [NineSlice](https://github.com/modurili/NineSlice) | もづりぃ | `NineSlicePlugin` | `NineSlice` のうち本体エフェクト（`NineSlicePlugin`）のみ対象 |
| [PolarDistortion](https://github.com/mes51/YMM_PolarDistortion/) | 肉(mes) | `YMM_PolarDistortion` |  |
| [ProjectionSettings](https://github.com/panko200/ProjectionSettings) | イヤホンᖰ ᖳ | `ProjectionSettings` |  |
| [Sa_chromablur](https://github.com/sabiasagimp4-ai/Sa_chromablur) | さブ | `SaChromaticAberration` |  |
| [TextBezierプラグイン](https://github.com/Salmon-P-0517/ymm4-plugin-TextBezier) | Salmon_P | `TextBezier` |  |
| [Unmultプラグイン](https://github.com/mes51/YMM_Unmult/) | 肉(mes) | `YMM_Unmult` |  |
| [Volumetric FractalNoise](https://github.com/mes51/YMM_VolumetricFractalNoise/) | 肉(mes) | `YMM_VolumetricFractalNoise` |  |
| [WaveplusEffect](https://github.com/panko200/WaveplusEffect) | イヤホンᖰ ᖳ | `Waveplus` |  |
| [YMM4-LiquidGlass](https://github.com/namakemono-san/YMM4-LiquidGlass) | なまけもの | `YMM4LiquidGlass` |  |
| [YMM4_ntsc-rs](https://github.com/panko200/YMM4_ntsc-rs) | イヤホンᖰ ᖳ | `YMM4_ntsc-rs` |  |
| [YMM4AntiAliasPlugin](https://drive.google.com/file/d/1Fw3FvkpFqgjF558_vFF_-4J8kQ7wJ9Db/view) | Ambrose Starlit | `YMM4AntiAliasPlugin` |  |
| [YMM4LayerGroupWindSwayPlugin](https://drive.google.com/file/d/1ivVc2xz6GcM9XC8hGMk5WMiBmgbo709Y/view) | Ambrose Starlit | `YMM4LayerGroupWindSwayPlugin` |  |
| [YMM4PuppetKai](https://github.com/tebasaki-bsg/YMM4PuppetKai) | tebasaki-bsg | `YMM4PuppetKai` |  |
| [YMM4扇クリッピングプラグイン](https://benikazura.booth.pm/items/6015501) | べにかずら | `FanClipping` |  |
| [YMM4縁取りTプラグイン](https://benikazura.booth.pm/items/6361884) | べにかずら | `OutlineT` |  |
| [YMM_BrokenJpeg](https://github.com/mes51/YMM_BrokenJpeg) | 肉(mes) | `YMM_BrokenJpeg` |  |
| [Z_DepthofField](https://github.com/panko200/Z_DepthofField) | イヤホンᖰ ᖳ | `Z_DepthofField` |  |
| [アスペクト比自動調整](https://benikazura.booth.pm/items/7231141) | べにかずら | `AutomaticAspectRatio` |  |
| [アーチ配置プラグイン](https://github.com/Dolphin-kun/ArcText) | いるかぁぁ | `ArcText` |  |
| [ウェーブテキストプラグイン](https://benikazura.booth.pm/items/5734530) | べにかずら | `WaveText` |  |
| [カスタム複製エフェクト](https://github.com/sinBetaKun/CustomCloneEffectPlugin) | sinβ | `CustomCloneEffectPlugin` |  |
| [シャッフルテキスト](https://github.com/Dolphin-kun/ShuffleText) | いるかぁぁ | `ShuffleTextColor` | `シャッフルテキスト` のうち `ShuffleTextColor` のみ対象 |
| [スクロールプラグイン](https://benikazura.booth.pm/items/5370333) | べにかずら | `ScrollEffect` |  |
| [スポットライト](https://github.com/hatankokka/YMM4-SpotlightEffect) | 破綻国家研究所 | `SpotlightEffect` |  |
| [スロープブラー](https://github.com/leftcontroller0518/SlopeBlur) | 左コントローラー | `SlopeBlur` |  |
| [タービュレントディスプレイス](https://github.com/leftcontroller0518/TurbulentDisplace) | 左コントローラー | `TurbulentDisplace` |  |
| [チャンネルリマップ](https://github.com/leftcontroller0518/ChannelRemap) | 左コントローラー | `YMM4ChannelRemap` |  |
| [トライトーン](https://github.com/ENU-DAYO/YMM4TritoneVideoEffect) | えぬ | `TritoneVideoEffect` |  |
| [パーツ分解](https://github.com/Dolphin-kun/PartsSplitter) | いるかぁぁ | `PartsSplitter` |  |
| [ピクセルソート](https://github.com/tenkonta/YMM4-PixelSorterEffect) | tenContΔ | `PixelSorterEffect` |  |
| [フィット回転](https://github.com/tetra-te/FitRotateEffect) | てとら | `FitRotateEffect` |  |
| [モザイク縁取り](https://github.com/tetra-te/MosaicOutlineEffect) | てとら | `MosaicOutlineEffect` |  |
| [ライン行進エフェクト](https://github.com/tanazun/LineMarchEffect) | たなずん | `LineMarchEffect` |  |
| [リリックモーションしながら登場退場](https://github.com/Dolphin-kun/LyricMotion) | いるかぁぁ | `LyricMotion` |  |
| [ループウェーブクリップ](https://drive.google.com/file/d/1Nh57_Wien4O---3YeKIlVW9zp_N8y8oC/view) | Ambrose Starlit | `YMM4LoopWaveClipPlugin` |  |
| [レイヤー別スライド](https://drive.google.com/file/d/1Vzx5ZHMeXVEnCD5SsJoQ_F9gFm-DSUxV/view) | Ambrose Starlit | `YMM4LayerGroupSlidePlugin` |  |
| [伸びる影（内側）](https://github.com/panko200/LongShadowInner) | イヤホンᖰ ᖳ | `LongShadowInner` |  |
| [反射](https://github.com/Dolphin-kun/ReflectEffect) | いるかぁぁ | `Reflection` |  |
| [塗りつぶしアルファ](https://github.com/tetra-te/AlphaFillEffect) | てとら | `AlphaFillEffect` |  |
| [拡大縮小（描画位置）](https://github.com/tetra-te/ZoomDrawPositionEffect) | てとら | `ZoomDrawPositionEffect` |  |
| [指定時にのみ表示](https://github.com/tetra-te/SpecifiedShowEffect) | てとら | `SpecifiedShowEffect` |  |
| [指定秒間回転](https://github.com/HAIsanGames813/RotationPerSecondEffect) | ハイさんgames | `Rotationpersecondeffect` |  |
| [描画設定](https://github.com/HAIsanGames813/DrawingSettingsEffect) | ハイさんgames | `DrawingSettingsEffect` |  |
| [時間差複製エフェクト](https://github.com/sinBetaKun/ShiftCloneEffectPlugin/) | sinβ | `ShiftCloneEffectPlugin` |  |
| [比率クリッピング](https://github.com/tetra-te/RatioCropEffect) | てとら | `RatioCropEffect` |  |
| [比率描画](https://github.com/HAIsanGames813/ProportionalDrawingPlugin) | ハイさんgames | `ProportionalDrawingPlugin` |  |
| [波打ち（極座標）](https://ymm4-info.net/ymme/%E6%B3%A2%E6%89%93%E3%81%A1%EF%BC%88%E6%A5%B5%E5%BA%A7%E6%A8%99%EF%BC%89) | sinβ | `CircleWave` |  |
| [画面を横断](https://benikazura.booth.pm/items/7023254) | べにかずら | `CrossingScreen` |  |
| [疑似3D押し出し](https://github.com/panko200/Pseudo3DExtrusion) | イヤホンᖰ ᖳ | `Pseudo3DExtrusion` |  |
| [疑似3D球体](https://github.com/panko200/Pseudo3DSphere) | イヤホンᖰ ᖳ | `Pseudo3DSphere` |  |
| [疑似3D線](https://github.com/panko200/Pseudo3DLine) | イヤホンᖰ ᖳ | `Pseudo3DLine` |  |
| [疑似不透明度プラグイン](https://benikazura.booth.pm/items/5156386) | べにかずら | `PseudoOpacityEffect` |  |
| [瞬間ランダムワープ](https://github.com/tsuka0/YMM4-InstantRandomWarp) | つっかー | `InstantRandomWarp` |  |
| [縁取り（引き延ばし）](https://github.com/panko200/ColoredCollar) | イヤホンᖰ ᖳ | `ColoredCollar_S` |  |
| [縁取り（拡張）](https://github.com/panko200/OutlineExtension) | イヤホンᖰ ᖳ | `OutlineExtension` |  |
| [縮小合成（ドロステ）](https://github.com/HAIsanGames813/ShrinkCompositeEffect) | ハイさんgames | `ShrinkCompositeEffect` |  |
| [色温度補正](https://github.com/panko200/ColorTemperatureCorrection) | イヤホンᖰ ᖳ | `ColorTemperatureCorrection` |  |
| [雪・雨エフェクトプラグイン](https://drive.google.com/file/d/17vuYJPSpn1VWft_JrVV-k76TpIRf912S/view) | Ambrose Starlit | `YMM4WeatherFallEffectPlugin` |  |
| [非遅延描画（旧 描画変換）プラグイン](https://benikazura.booth.pm/items/5199154) | べにかずら | `DrawConversionEffect` |  |
| [領域内拡大縮小](https://github.com/HAIsanGames813/CropZoomEffect) | ハイさんgames | `CropZoomEffect` |  |
| [領域切り抜き](https://github.com/tebasaki-bsg/YMM4AreaCut) | tebasaki-bsg | `YMM4AreaCut` |  |

## 図形

| プラグイン名 | 作者 | 対象アセンブリ | 備考 |
| --- | --- | --- | --- |
| [YMM4 Ransom Note](https://github.com/namakemono-san/YMM4-RansomNote) | なまけもの | `YMM4RansomNote` |  |

## 立ち絵

現在、並列描画の対象としている立ち絵プラグインはありません。

立ち絵プラグインは内部キャッシュの共有や前フレームの状態に依存する実装が多く、並列で描画すると表示崩れやエラーの原因になるため、安全のため 1 つの描画担当で処理します。

## 模様

現在、並列描画の対象としている模様（ブラシ）プラグインはありません。

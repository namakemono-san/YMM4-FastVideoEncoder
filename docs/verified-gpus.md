# 動作確認済み GPU 一覧

ゆっくりMovieMaker4（以下、YMM4）向けに公開している **YMM4 Fast Video Encoder** の内蔵ハードウェアエンコーダー（`D3D12 H.264` / `Media Foundation H.264`）で、書き出し完了を確認できた GPU の一覧です。

- **この一覧に載っていない GPU でも、H.264 ハードウェアエンコードに対応していれば動作します。** 非対応の環境では自動で「フォールバック時の出力」に切り替わります。
- 掲載対象は、内蔵エンコーダーで書き出し完了を確認できた GPU のみです（外部フォールバック出力のみで動作した環境は含みません）。
- 汎用名で世代が判別できない内蔵 GPU のみ、確認できた搭載 CPU を備考に記載しています。
- 匿名統計や動作報告で確認できた機種を随時追記します。

## 目次

- [NVIDIA（17 機種）](#nvidia)
- [AMD（1 機種）](#amd)
- [Intel（4 機種）](#intel)

## NVIDIA

| GPU | OS | エンコーダー | 備考 |
| --- | --- | --- | --- |
| NVIDIA GeForce GTX 1070 | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 2070 SUPER | Windows 10 | Media Foundation H.264 |  |
| NVIDIA GeForce RTX 3050 Ti Laptop GPU | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 3060 | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 3060 Ti | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 3080 Ti Laptop GPU | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 3090 | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 4060 Ti | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 4070 | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 4070 SUPER | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 4080 SUPER | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 5050 Laptop GPU | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 5060 | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 5060 Ti | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 5070 | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 5070 Ti | Windows 11 | D3D12 H.264 |  |
| NVIDIA GeForce RTX 5080 | Windows 11 | D3D12 H.264 |  |

## AMD

| GPU | OS | エンコーダー | 備考 |
| --- | --- | --- | --- |
| AMD Radeon RX 9070 XT | Windows 11 | D3D12 H.264 |  |

## Intel

| GPU | OS | エンコーダー | 備考 |
| --- | --- | --- | --- |
| Intel(R) Arc(TM) B570 Graphics | Windows 11 | D3D12 H.264 |  |
| Intel(R) Graphics | Windows 11 | D3D12 H.264 | Intel N150 内蔵 |
| Intel(R) UHD Graphics | Windows 11 | D3D12 H.264 |  |
| Intel(R) UHD Graphics 600 | Windows 10 | Media Foundation H.264 |  |

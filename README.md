# uuvr-tsuicam-adapter

UUVR（Universal Unity VR）で VR 化した Unity のゲームを tsuicam のカメラに対応させる BepInEx 5 のプラグインです。ゲームのカメラをコピーしてパネルの位置から 1920x1080 で描き、Spout2 で送ります。

対応: Mono、Unity 2018〜2019、従来の描画方式、Direct3D 11。URP と IL2CPP は未対応です。

## ビルド

.NET SDK、BepInEx 5 を入れた Unity のゲーム、[tsuicam-adapter-kit](https://github.com/tsuicam/tsuicam-adapter-kit) が必要です。`kit/` にサブモジュールとして入っているので、取得には `git clone --recursive` を使ってください。`TsuicamKit.dll` は含まれないので、`kit/README.md` の手順でビルドして、`kit/bin/TsuicamKit.dll` に置きます。

```
dotnet build -c Release -p:GameDir="<ゲームのフォルダー>" -p:GameManaged="<ゲームの Managed フォルダー>"
```

指定しないときは、Steam の標準の場所にある DUSK を使います。

## 入れ方

ゲームの `BepInEx\plugins\TsuicamUUVR\` に `TsuicamUUVR.dll` と `TsuicamKit.dll` を入れます。

同じ場所に `tsuicam_uuvr.properties` を置くと設定できます。ゲーム中に書き換えても反映されます。

| 項目 | 内容 |
|---|---|
| `horizonLock` | `true` でカメラがゲーム側の上下や傾きにつられない |
| `port` | 受信ポート（初期値 39570）。変えたらゲームを起動し直す |
| `copyEffects` | `true` でゲームの画面効果をカメラの映像にも付ける |

## ライセンス

MIT（`LICENSE`）

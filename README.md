# ts590-winkey-bridge (KyBridge)

[English](#english)

TS-590のUSBケーブル1本で、コンテストロガーの**リグコントロールとCW送信を同時に**使うためのWindows用ソフトです。N1MM Logger+、zLog、CTESTWIN、DXLogで使えます。追加のハードウェアは要りません。

- ロガーからは「Kenwoodのリグ」と「WinKeyer」に見えます
- CWの文字を、TS-590の`KY`コマンドに変換して送ります
- **送信中にコールサインを直すと、まだ送っていない文字に反映されます**（CTESTWINを除く）
- リグのつまみで速度を変えても追従します
- 通知領域（インジケーター）に常駐します

```
ロガー ─ COM10 ⇔ COM11 ─┐
        (リグコン)       ├─ KyBridge ─ COM6 ─ USB ─ TS-590
ロガー ─ COM4  ⇔ COM5  ─┘
        (WinKeyer)
```

## 動作確認の範囲

TS-590S（ファームウェア2.03）とWindows 11で確認しました。

| ロガー | リグコンとCW | 送信中のコール訂正 |
|---|---|---|
| N1MM Logger+ | ○（v2.3で確認） | ○ |
| zLog | ○ | ○ |
| CTESTWIN 4.56 | ○ | ×（ロガーの仕様） |
| DXLog.net 2.6.40 | ○ | ○ |

- zLog、CTESTWIN、DXLogは、ブレークインOFFのサイドトーンで確認しました。
- TS-590SGとほかのKenwood機は未確認です。

## 必要なもの

- Windowsと.NET Framework 4.x（Windows 10/11には標準で入っています）
- TS-590のUSBドライバー（Silicon Labs CP210x）
- 仮想COMポートを作る [com0com](https://sourceforge.net/projects/com0com/)（署名付きの版）

## 準備

ポート番号は例です。空いている番号に読み替えてください。

1. **仮想COMポート**: com0comで`COM10 ⇔ COM11`と`COM4 ⇔ COM5`の2組を作ります。
2. **リグ**: USBの通信速度を115200bpsにします。CWを実際に送信するときは、ブレークインをONにします。
3. **ソフト**: [Releases](https://github.com/jk1fui/ts590-winkey-bridge/releases)からzipをダウンロードし、好きなフォルダに展開します。自分でビルドする場合は`build.bat`を実行してください（開発環境のインストールは要りません）。
4. **ポート番号**: `start-bridge.bat`の`--rig`をTS-590の実際のCOM番号に合わせます。
5. **ロガー**: 次のように設定します。リグの本物のCOMポート（例ではCOM6）は**指定しない**でください。

| ロガー | リグコン（COM10） | CW（COM4） |
|---|---|---|
| N1MM+ | 「Config」→「Configure Ports, Mode Control, Winkey, etc...」でRadio = TS-590、115200bps、8N1。「PTT via Radio Command CW Mode」は**外す** | 同じ画面でCW/OtherとWinKeyにチェック、VFO Nr = 1 |
| zLog | リグコントロールでTS-590を選ぶ | キーイングのポートに指定し、WinKeyerの使用をON |
| CTESTWIN | 「設定」→「リグコントロール設定」でKenwood(new)、115200bps。「YAESU新リグ/Kenwood ハードフローコントロールしない」にチェック | 「CW」→「CWパラメータ設定」のCWポートでWinKeyerを選ぶ |
| DXLog | 「Options」→「Configure interfaces」でRadio 1 = TS-590S、115200bps、8N1 | 同じ画面でWinKey |

DXLogで「Two serial devices are the same.」と出たら、チェックの入っていない行にも同じCOM番号が残っています。空いている番号に変えてください。

## 使い方

1. `start-bridge.bat`を起動します。通知領域に緑の「K」が出れば動作中です。
2. ロガーを起動します。COM10とCOM4を使えるのは一度に1つのロガーだけなので、ほかのロガーは終了しておきます。

| アイコン | 意味 |
|---|---|
| 緑 | 動作中 |
| 橙 | 動作中。リグコンからの送信コマンドを遮断（`--no-tx`） |
| 赤 | 停止中。3秒ごとに自動でつなぎ直します。右クリックの「再接続」でも試せます |

ダブルクリックで送出の記録を表示します。ロガーとの詳しいやり取りは`kybridge.log`に残ります（起動のたびに作り直し）。

### オプション

| オプション | 既定 | 説明 |
|---|---|---|
| `--rig COM6` | 必須 | TS-590のCOMポート |
| `--cat COM11` | 必須 | リグコン用の仮想ペアのうち、ロガーに指定しない側 |
| `--wk COM5` | 必須 | WinKeyer用の仮想ペアのうち、ロガーに指定しない側 |
| `--baud 115200` | 115200 | リグとの通信速度 |
| `--lead 150` | 150 | 次の文字を何ms前に渡すか。小さいほど遅くまで訂正できますが、途切れやすくなります |
| `--hold 1200` | 1200 | コールを消した所まで来たとき、打ち直しを最大何ms待つか |
| `--no-tx` | | リグコンからの`TX`と`VX`設定コマンドを遮断。`KY`によるCW送信は止めません |
| `--trace` | | 詳しいやり取りを記録の画面にも出す |

## 制限

- すでにリグへ渡した1〜2文字は訂正できません。
- CTESTWINは、Enter（F4）を押した時点のコールをまとめて送り、後の訂正を送ってきません。このため、送信中の訂正は反映されません。
- 重み、サイドトーン、PTT遅延などのWinKeyer設定は無視し、リグ側の設定に従います。
- 連続送信（TUNE）には対応していません。

## しくみ

TS-590の`KY`コマンドは、文字欄がちょうど24文字でないとエラーになります。TS-590Sで測ったところ、次の違いがありました。

| 24文字への埋め方 | `E`を1文字ずつ送ったときの間隔（40wpm） |
|---|---|
| 後ろを空白で埋める | 237.5ms（余分な語間が入る） |
| **前を空白で埋める** | **119.2ms**（理論どおり） |

そこで、前を空白で埋めた`KY`を、前の文字が終わる約150ms前に1文字ずつ送っています。残りの文字はPC側にあるので、WinKeyerのバッファ操作コマンド（`0x16`、`0x08`）で送信中でも書き換えられます（N1MM+）。zLogとDXLogは、1文字送るたびにWinKeyerからの返事を待って次の文字を送ってくるので、その時点のコールが送られます。

文字を渡す時刻は、符号の長さと速度から計算します。リグのつまみで速度が変わっても合うように、`KS;`を約0.25秒ごとに問い合わせています（この応答はロガーには渡しません）。

## テスト

模擬リグを使うので、リグも仮想COMポートも要りません。

```bat
KyBridge.exe --selftest > selftest.txt
KyBridge.exe --traytest > traytest.txt
```

## 関連プロジェクト

- [TX-5DR](https://github.com/boybook/tx-5dr)
- [CatHub](https://github.com/treitforge/cathub): 本物のWinKeyerを複数のソフトで共有

---

## English

Use **CAT control and CW keying at the same time** over the TS-590's single USB cable. Works with N1MM Logger+, zLog, CTESTWIN and DXLog. Software only, no extra hardware.

- Looks like a Kenwood radio and a WinKeyer to the logger
- Converts CW text into the TS-590's `KY` command
- **Callsign edits made while sending are applied to characters not yet sent** (except with CTESTWIN)
- Follows speed changes made with the radio's knob
- Runs in the notification area (the user interface is in Japanese)

**Tested with:** TS-590S (firmware 2.03) and Windows 11.

| Logger | CAT and CW | Callsign edits while sending |
|---|---|---|
| N1MM Logger+ | Yes (checked with v2.3) | Yes |
| zLog | Yes | Yes |
| CTESTWIN 4.56 | Yes | No (the logger does not send them) |
| DXLog.net 2.6.40 | Yes | Yes |

zLog, CTESTWIN and DXLog were checked by sidetone with break-in off. The TS-590SG and other Kenwood radios are untested.

### Setup

Port numbers are examples.

1. Install the signed version of [com0com](https://sourceforge.net/projects/com0com/) and create two pairs: `COM10 <-> COM11` and `COM4 <-> COM5`.
2. Set the radio's USB speed to 115200 bps, and turn break-in ON when you want to transmit.
3. Download the zip from [Releases](https://github.com/jk1fui/ts590-winkey-bridge/releases) and extract it, or run `build.bat` to build `KyBridge.exe` with the compiler included in .NET Framework 4.x.
4. Set `--rig` in `start-bridge.bat` to your TS-590's real COM port.
5. Set up the logger. Do not assign the radio's real COM port in it.
   - N1MM+: COM10 = radio TS-590, 115200, 8N1, "PTT via Radio Command CW Mode" **unchecked**; COM4 = CW/Other and WinKey checked, VFO Nr = 1
   - zLog: COM10 = rig control, TS-590; COM4 = keying port with WinKeyer enabled
   - CTESTWIN: COM10 = Kenwood(new), 115200, with the "no hardware flow control" box for new Yaesu/Kenwood checked; COM4 = WinKeyer as the CW port
   - DXLog: COM10 = Radio 1, TS-590S, 115200, 8N1; COM4 = WinKey. If it says "Two serial devices are the same.", change the duplicate COM number on the unchecked rows too
6. Run `start-bridge.bat` first, then the logger (one logger at a time). A green "K" icon means it is running; red means it has stopped and is retrying every 3 seconds (right-click, 再接続 = reconnect now, 終了 = exit).

### Options

| Option | Default | Meaning |
|---|---|---|
| `--rig`, `--cat`, `--wk` | required | Radio port, and the bridge-side ports of the CAT and WinKeyer pairs |
| `--baud` | 115200 | Radio port speed |
| `--lead` | 150 | How many ms early the next character is handed to the radio |
| `--hold` | 1200 | How many ms to wait for retyping when sending reaches an erased character |
| `--no-tx` | | Blocks `TX` and `VX`-setting commands from CAT. It does not stop `KY` keying |
| `--trace` | | Shows detailed traffic in the log window |

### How it works

`KY` requires a text field of exactly 24 characters. On the TS-590S, padding *after* the text adds a word space after every block, while padding *before* it does not. KyBridge therefore sends one front-padded character at a time, about 150 ms before the previous one ends, and keeps the rest editable through the WinKeyer buffer commands (`0x16`, `0x08`). It polls `KS;` about every 0.25 s to follow the radio's speed knob.

The one or two characters already handed to the radio cannot be changed.

## License

[MIT](LICENSE)

This is an unofficial project, not affiliated with JVCKENWOOD, K1EL or the authors of the loggers named above.

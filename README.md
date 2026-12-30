# ts590-winkey-bridge (KyBridge)

[English](#english)

TS-590のUSBケーブル1本で、N1MM Logger+の**リグコントロールとCW送信を同時に**使うためのWindows用ソフトです。追加のハードウェアは要りません。

- N1MM+からは「Kenwoodのリグ」と「WinKeyer」に見えます
- CWの文字を、TS-590の`KY`コマンドに変換して送ります
- **送信中にコールサインを直すと、まだ送っていない文字に反映されます**
- 通知領域（インジケーター）に常駐します

```
N1MM+ ─ COM10 ⇔ COM11 ─┐
        (リグコン)       ├─ KyBridge ─ COM6 ─ USB ─ TS-590
N1MM+ ─ COM4  ⇔ COM5  ─┘
        (WinKeyer)
```

> [!WARNING]
> リグのブレークインがONのとき、N1MM+からCWを送ると**実際に電波が出ます**。最初はダミーロードをつないで試してください。

## 動作確認の範囲

| 項目 | 状況 |
|---|---|
| TS-590S（ファームウェア2.03）+ N1MM Logger+ + Windows 11 | 動作を確認 |
| 40wpmでの送信 | ダミーロードで確認（1文字ずつ渡す方式にする前の版） |
| 送信中のコール訂正 | 模擬リグの自動テストと、N1MM+の実機操作で確認 |
| TS-590SG、ほかのKenwood機、ほかのロガー | 未確認 |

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
5. **N1MM+**: 「Config」→「Configure Ports, Mode Control, Winkey, etc...」で次のように設定します。

| ポート | 設定 |
|---|---|
| COM10 | Radio = TS-590、115200bps、8N1。「PTT via Radio Command CW Mode」は**外す** |
| COM4 | CW/Otherにチェック、WinKeyにチェック、VFO Nr = 1 |

N1MM+には、リグの本物のCOMポート（例ではCOM6）を**指定しない**でください。

## 使い方

1. `start-bridge.bat`を起動します。通知領域に緑の「K」が出れば動作中です。
2. N1MM+を起動します。

| アイコン | 意味 |
|---|---|
| 緑 | 動作中 |
| 橙 | 動作中。リグコンからの送信コマンドを遮断（`--no-tx`） |
| 赤 | 停止中。原因を直して、右クリックから「再接続」 |

ダブルクリックで送出の記録を表示します。N1MM+との詳しいやり取りは`kybridge.log`に残ります（起動のたびに作り直し）。

### オプション

| オプション | 既定 | 説明 |
|---|---|---|
| `--rig COM6` | 必須 | TS-590のCOMポート |
| `--cat COM11` | 必須 | リグコン用の仮想ペアのうち、N1MM+に指定しない側 |
| `--wk COM5` | 必須 | WinKeyer用の仮想ペアのうち、N1MM+に指定しない側 |
| `--baud 115200` | 115200 | リグとの通信速度 |
| `--lead 150` | 150 | 次の文字を何ms前に渡すか。小さいほど遅くまで訂正できますが、途切れやすくなります |
| `--hold 1200` | 1200 | コールを消した所まで来たとき、打ち直しを最大何ms待つか |
| `--no-tx` | | リグコンからの`TX`と`VX`設定コマンドを遮断。ブレークインがONなら`KY`による送信は**止まりません** |
| `--trace` | | 詳しいやり取りを記録の画面にも出す |

## 制限

- すでにリグへ渡した1〜2文字は訂正できません。
- 重み、サイドトーン、PTT遅延などのWinKeyer設定は無視し、リグ側の設定に従います。
- 連続送信（TUNE）には対応していません。

## しくみ

TS-590の`KY`コマンドは、文字欄がちょうど24文字でないとエラーになります。TS-590Sで測ったところ、次の違いがありました。

| 24文字への埋め方 | `E`を1文字ずつ送ったときの間隔（40wpm） |
|---|---|
| 後ろを空白で埋める | 237.5ms（余分な語間が入る） |
| **前を空白で埋める** | **119.2ms**（理論どおり） |

そこで、前を空白で埋めた`KY`を、前の文字が終わる約150ms前に1文字ずつ送っています。残りの文字はPC側にあるので、WinKeyerのバッファ操作コマンド（`0x16`、`0x08`）で送信中でも書き換えられます。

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

Use **CAT control and CW keying at the same time** over the TS-590's single USB cable with N1MM Logger+. Software only, no extra hardware.

- Looks like a Kenwood radio and a WinKeyer to N1MM+
- Converts CW text into the TS-590's `KY` command
- **Callsign edits made while sending are applied to characters not yet sent**
- Runs in the notification area (the user interface is in Japanese)

> [!WARNING]
> With break-in ON, sending CW from N1MM+ **really transmits**. Test into a dummy load first.

**Tested with:** TS-590S (firmware 2.03), N1MM Logger+, Windows 11. The 40 wpm on-air timing was checked into a dummy load with an earlier version that sent text in blocks. The TS-590SG, other Kenwood radios and other loggers are untested.

### Setup

Port numbers are examples.

1. Install the signed version of [com0com](https://sourceforge.net/projects/com0com/) and create two pairs: `COM10 <-> COM11` and `COM4 <-> COM5`.
2. Set the radio's USB speed to 115200 bps, and turn break-in ON when you want to transmit.
3. Download the zip from [Releases](https://github.com/jk1fui/ts590-winkey-bridge/releases) and extract it, or run `build.bat` to build `KyBridge.exe` with the compiler included in .NET Framework 4.x.
4. Set `--rig` in `start-bridge.bat` to your TS-590's real COM port.
5. In the N1MM+ Configurer:
   - COM10: radio TS-590, 115200, 8N1, "PTT via Radio Command CW Mode" **unchecked**
   - COM4: CW/Other checked, WinKey checked, VFO Nr = 1
   - Do not assign the radio's real COM port in N1MM+.
6. Run `start-bridge.bat` first, then N1MM+. A green "K" icon means it is running; red means it has stopped (right-click, 再接続 = reconnect, 終了 = exit).

### Options

| Option | Default | Meaning |
|---|---|---|
| `--rig`, `--cat`, `--wk` | required | Radio port, and the bridge-side ports of the CAT and WinKeyer pairs |
| `--baud` | 115200 | Radio port speed |
| `--lead` | 150 | How many ms early the next character is handed to the radio |
| `--hold` | 1200 | How many ms to wait for retyping when sending reaches an erased character |
| `--no-tx` | | Blocks `TX` and `VX`-setting commands from CAT. It does **not** stop `KY` keying when break-in is ON |
| `--trace` | | Shows detailed traffic in the log window |

### How it works

`KY` requires a text field of exactly 24 characters. On the TS-590S, padding *after* the text adds a word space after every block, while padding *before* it does not. KyBridge therefore sends one front-padded character at a time, about 150 ms before the previous one ends, and keeps the rest editable through the WinKeyer buffer commands (`0x16`, `0x08`).

The one or two characters already handed to the radio cannot be changed.

## License

[MIT](LICENSE)

This is an unofficial project, not affiliated with JVCKENWOOD, K1EL or the N1MM Logger+ team.

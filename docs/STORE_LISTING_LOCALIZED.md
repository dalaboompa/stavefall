# Localized Microsoft Store Listings: Stavefall 1.4.0

Copy-paste-ready **plain text** for Partner Center (**Store listings**) covering all 7 additional package languages declared in `packaging/msix/AppxManifest.xml`:

1. [Chinese (Simplified) — `zh-CN`](#chinese-simplified-zh-cn)
2. [Japanese — `ja-JP`](#japanese-ja-jp)
3. [Korean — `ko-KR`](#korean-ko-kr)
4. [Spanish — `es-ES`](#spanish-es-es)
5. [French — `fr-FR`](#french-fr-fr)
6. [German — `de-DE`](#german-de-de)
7. [Arabic — `ar-SA`](#arabic-ar-sa)

All fields respect Partner Center limits (Short description ≤ 1,000, Description ≤ 10,000, What's new ≤ 1,500, up to 20 features ≤ 200 each, up to 7 search terms ≤ 40 each, captions ≤ 200 each).

### Localized 1920×1080 Store Showcase Screenshots
Each language has its own dedicated set of **8 framed `1920×1080` Store Showcase slides** (with both authentic in-app UI captures and native DirectWrite headlines/subheads in that language — including full Right-to-Left layout for `ar-SA`) under `artifacts\store-screenshots\store-showcase\<lang>\`:

- `en-US`: `artifacts\store-screenshots\store-showcase\en-US\` (also mirrored at `store-showcase\`)
- `zh-CN`: `artifacts\store-screenshots\store-showcase\zh-CN\`
- `ja-JP`: `artifacts\store-screenshots\store-showcase\ja-JP\`
- `ko-KR`: `artifacts\store-screenshots\store-showcase\ko-KR\`
- `es-ES`: `artifacts\store-screenshots\store-showcase\es-ES\`
- `fr-FR`: `artifacts\store-screenshots\store-showcase\fr-FR\`
- `de-DE`: `artifacts\store-screenshots\store-showcase\de-DE\`
- `ar-SA`: `artifacts\store-screenshots\store-showcase\ar-SA\`

Upload slides `01` through `08` in numbered order for each language in Partner Center (**Store listings → <Language> → Screenshots**), or assemble the complete Partner Center import folder with `python scripts/build-store-import.py`. To regenerate all 64 slides from source:

```powershell
dotnet test tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj -c Release -p:Platform=x64 --no-restore --filter Category=LocalizedStoreShowcase -e STAVEFALL_LOCALIZED_SHOWCASE_DIR="$PWD\artifacts\store-screenshots"
```

---

## Chinese (Simplified) (`zh-CN`)

### Short description
```text
用瀑布流音符、标准大谱表五线谱和内置钢琴音色按自己的节奏学钢琴——100% 离线，无订阅、无账号、无广告。即插即用 USB 或蓝牙 MIDI 键盘，也可直接用电脑键盘开始弹奏。内置等待模式、48 首分级曲目、即时曲库搜索与排序，并支持导入 MIDI 与带 1–5 指法的 MusicXML 乐谱。
```

### Description
```text
用瀑布流音符、标准大谱表五线谱和内置低延迟钢琴音色按自己的节奏学钢琴——100% 离线，无订阅、无账号、无广告。

连接任意 USB 或蓝牙 MIDI 键盘即可弹奏，或直接使用电脑键盘与触屏开始练习。无论你是刚接触钢琴的新手，还是正在攻克高难度古典乐段，Stavefall 都能将你的 Windows 电脑变成专注、纯净的钢琴练习室。

开箱即弹 — 内置钢琴音色
• 内置低延迟钢琴音源，支持细腻的力度动态与延音踏板效果，无需安装任何外部合成器或音色库。
• 支持电脑键盘钢琴（两八度即时演奏）、屏幕触控/鼠标琴键、聆听示范模式，以及无内置扬声器的 USB MIDI 控制器监听。
• 想用数码钢琴自带扬声器发声？随时切换至“钢琴扬声器（MIDI 输出）”；未连接外部输出端口时自动回退至内置钢琴，绝不静音。

按自己的节奏练习 — 智能练习模式
• 等待模式：在每个音符或和弦处自动暂停，直到你同时按下正确的琴键，容忍轻微抢拍并忽略已按住琴键的误触，零压力攻克新曲。
• 跟弹开始准备：默认“等待首个按键”，按下开篇音符或和弦瞬间即刻起奏；也可在设置中切换为可调倒计时（0–10 秒，默认 3 秒）。
• 智能暂停回退：跟弹中途暂停时，自动回退到暂停位置或紧邻其前的音符/和弦处，恢复播放后可顺畅补弹漏掉的音符。
• 左右手与速度掌控：自由选择右手、左手或双手练习并支持自动演奏另一只手；25%–150% 变速、时间轴任意小节循环、结后一键“循环此小节”专攻错音小节，以及达标自动提速的提速训练。

瀑布流、五线谱与分屏视图自由切换
• 实时切换瀑布流音符（88 键键盘）、Bravura 精排大谱表五线谱，或上下同步的分屏视图。
• 跨小节平滑滚动，播放线精准居中于音符起拍点，支持小调等音拼写、调号还原记号，并在五线谱与瀑布流上同步显示 1–5 指法。
• 内置离线自动指法（基于 PianoPlayer）：根据手掌大小（XXS–XXL）为任意 MIDI 或 MusicXML 乐谱自动生成 1–5 指法，支持搜索深度（自动或 5–9）、双手/仅右手/仅左手、全曲或指定小节范围、保留现有指法作为锚点及一键撤销。
• 实时评定完美、良好、不错与漏弹，统计连击与准确率，并同时使用形状与颜色标记（对色觉障碍友好）。

48 首分级曲目 + MIDI 与 MusicXML 导入
• 内置 48 首分级公版练习曲（入门、初级、中级、高级），涵盖《玛丽有只小羊羔》《欢乐颂》《致爱丽丝》、巴赫《创意曲第一号》及肖邦《升 c 小调圆舞曲 Op. 64 No. 2》等经典曲目。
• 支持导入标准 MIDI（.mid、.midi）与 MusicXML（.musicxml、.mxl、.xml）乐谱：点击导入、拖放到窗口任意位置，或在 Windows 资源管理器中双击直接打开。
• 即时曲库搜索与 8 种自动保存的排序方式（默认、名称 A–Z/Z–A、最近练习、最高分、时长、最近添加），并可自定义单轨分界点与多轨左右手分配。

即插即用 USB 与蓝牙 MIDI
• 自动连接免驱 USB MIDI 键盘与低功耗蓝牙（BLE）MIDI 数码钢琴，支持 Windows 11 多客户端端口共享与自动重连。

本地追踪进度，彻底离线私密
• 查看准确率趋势图、个人最佳成绩、练习历史与错音热点小节。
• 一键导出 CSV 练习记录，或在设置中将完整曲库、历史与设置打包备份/恢复为单个 .zip 文件。
• 永久 100% 离线：无账号、无订阅、无广告、无数据采集、无网络连接。
• 原生 Windows 11 / Windows 10 设计，支持浅色、深色与高对比度主题、文字缩放、屏幕阅读器及多语言界面。
```

### What's new in 1.4.0
```text
Stavefall 1.4.0 在 8 国语言本地化、无障碍体验、音频与 MIDI 稳定性、乐谱准确度及日常练琴体验方面带来全面升级：
• 错音热点与独立音量控制：在“进度”中按练习模式或整曲筛选历史记录，查看全曲库错音热点小节并一键“练习此小节”；在“设置”中新增内置钢琴与节拍器独立音量滑块。
• 完整的 8 语言与无障碍优化：快捷键指南、延迟校准、屏幕阅读器播报与全部悬浮提示现已完整支持 8 种语言，优化了阿拉伯语从右到左（RTL）排版，支持高对比度画布实时适配及界面文字缩放。
• 更可靠的音频与 MIDI：拔插耳机或音箱后自动恢复音频输出，加入平滑柔膝限幅防削波，优化 USB 与蓝牙 MIDI 异步检测与延音踏板处理，并支持资源管理器单实例打开乐谱。
• 乐谱准确度与数据安全：增强 MusicXML 反复记号、踏板、弱起小节与跨谱表连音线解析，改进三连音记谱与自动指法小节衔接，并为移除曲目与重置设置新增确认对话框。
```

### Product features (19)
1. 内置低延迟钢琴音源，支持力度动态与延音踏板，开箱即弹
2. 88 键瀑布流音符、Bravura 大谱表五线谱与实时分屏视图自由切换
3. 等待模式在每个音符或和弦处暂停，直到按下正确琴键
4. 跟弹开始准备：支持等待首个按键或 0–10 秒可调倒计时
5. 中途暂停智能回退至上一个音符或和弦，轻松补弹漏掉的音符
6. 内置 48 首从入门到高级的分级公版钢琴练习曲
7. 即时曲库搜索与 8 种保存的排序方式（名称、最近练习、最高分、时长等）
8. 支持导入标准 MIDI（.mid/.midi）与带 1–5 指法的 MusicXML（.musicxml/.mxl/.xml）
9. 拖放文件即可导入，或直接从 Windows 资源管理器打开 MIDI 与 MusicXML
10. 支持右手、左手或双手练习、自动演奏另一只手与自定义分轨
11. 25%–150% 变速、时间轴小节循环及自动提速训练
12. 练习结束后一键“循环此小节”，专注攻克失误最多的小节
13. 实时完美/良好/不错/漏弹评分、连击统计及颜色+形状双重提示
14. 即插即用 USB MIDI 与蓝牙低功耗（BLE）MIDI 键盘，支持自动重连
15. 电脑键盘钢琴模式：无实体钢琴也能弹奏两个八度
16. 练习进度面板：准确率趋势图、最佳成绩、CSV 导出与 .zip 备份恢复
17. 原生 Windows 11/10 设计，支持浅色/深色/高对比度主题、文字缩放与无障碍支持
18. 100% 离线私密：无账号、无订阅、无广告、无跟踪、无联网
19. 离线自动指法（PianoPlayer）：按手掌大小（XXS–XXL）自动生成 1–5 指法，并在五线谱与瀑布流同步显示

### Search terms (7)
`钢琴, 学钢琴, 钢琴练习, MIDI键盘, 五线谱, 瀑布流, MusicXML`

### Screenshot captions (8)
1. 按自己的节奏学钢琴：大谱表五线谱与瀑布流同步显示，等待模式会在正确按键前自动暂停。
2. 内置低延迟钢琴音色、实时连击与准确率评分，支持深色与浅色主题，开箱即弹。
3. 清晰的 Bravura 大谱表五线谱，跨小节平滑滚动并实时高亮命中与提示。
4. 内置 48 首分级练习曲，支持即时搜索、多维度排序及拖放导入 MIDI 与 MusicXML。
5. 导入 MusicXML（.musicxml/.mxl）乐谱，清晰呈现双手 1–5 指法标记。
6. 每次练习后定位失误最多的小节，一键“循环此小节”高效攻克难点。
7. 本地追踪准确率趋势与个人最佳成绩——100% 离线，支持 CSV 导出与 .zip 一键备份恢复。
8. 使用离线自动指法按手掌大小（XXS–XXL）生成 1–5 钢琴指法，在五线谱与瀑布流分屏视图中清晰呈现。

---

## Japanese (`ja-JP`)

### Short description
```text
フォーリングノーツ、大譜表の楽譜、内蔵ピアノ音源で自分のペースでピアノを練習。完全オフライン、サブスク・アカウント・広告なし。USB や Bluetooth MIDI キーボードをつなぐだけで演奏でき、PC キーボードでもすぐ始められます。待機モード、48 曲のレベル別練習曲、検索・並べ替え、1–5 の運指付き MusicXML／MIDI 読み込みに対応。
```

### Description
```text
フォーリングノーツ、見やすい大譜表の楽譜、内蔵低遅延ピアノ音源で、自分のペースでピアノを練習できます。完全オフライン、サブスクリプション不要、アカウント不要、広告なし。

USB または Bluetooth MIDI キーボードを接続するだけで演奏でき、PC キーボードやタッチ操作でも今すぐ始められます。初めての 1 曲からクラシックの難所練習まで、Windows PC を集中できるピアノ練習スタジオに変えます。

すぐに弾ける — 内蔵ピアノ音源
• 表現力豊かなベロシティとサステインペダルに対応した低遅延ピアノ音源を内蔵。外部シンセやサウンドフォント設定は不要です。
• PC ピアノ（2 オクターブ）、画面上のタッチ／マウス鍵盤、リスニングモード、スピーカー非搭載の USB MIDI コントローラーでもすぐに音が出ます。
• 電子ピアノ本体のスピーカーを使いたいときは、いつでも「ピアノスピーカー（MIDI 出力）」に切替可能。未接続時は自動で内蔵ピアノに切り替わります。

自分のペースで上達 — スマート練習モード
• 待機モード：正しい鍵盤や和音を押すまで一時停止するため、譜読みしながら無理なく練習できます。
• プレイアロング開始準備：最初の正しい鍵盤を押した瞬間に始まる「最初の鍵盤を待つ」（既定）か、0〜10 秒で調整できる「開始カウントダウン」（既定 3 秒）を選べます。
• スマート一時停止巻き戻し：曲の途中で一時停止すると、直前の音符・和音の位置へ自動で巻き戻り、再開時に弾き損ねた音から練習できます。
• 片手練習＆テンポ管理：右手・左手・両手切替、もう片方の手の自動演奏、25%〜150% テンポ調整、タイムライン小節ループ、苦手小節をすぐ練習できる「この小節をループ」、クリーン達成で速度を上げるスピードトレーナーを搭載。

フォーリングノーツ・楽譜・分割表示
• 88 鍵盤へのフォーリングノーツ、Bravura による美しい大譜表楽譜、両方を同期表示する分割表示をリアルタイムに切替可能。
• 小節をまたぐ滑らかなスクロール、音符中央に合う再生ライン、調号や臨時記号の正確な表記に加え、楽譜とフォーリングノーツの両方に 1–5 運指番号を表示します。
• オフライン自動運指（PianoPlayer 搭載）：手のサイズ（XXS–XXL）に合わせて任意の MIDI・MusicXML 曲に 1–5 運指を自動生成。探索深度（自動または 5–9）、両手・右手のみ・左手のみ、全曲または小節範囲指定、既存運指のアンカー保持、ワンクリック取り消しに対応します。
• Perfect／Good／OK／ミスのリアルタイム判定、コンボ・正確さ表示に加え、色だけでなく形でもフィードバックを示します。

48 曲のレベル別練習曲 ＋ MIDI・MusicXML インポート
• 入門から上級まで 48 曲のパブリックドメイン練習曲（メリーさんの羊、歓喜の歌、エリーゼのために、バッハ インヴェンション第 1 番、ショパン ワルツ Op. 64 No. 2 など）を収録。
• 標準 MIDI（.mid, .midi）や MusicXML（.musicxml, .mxl, .xml）をボタン、ドラッグ＆ドロップ、またはエクスプローラーから直接開いてインポート可能。
• タイトルやファイル名での即時検索、8 種類の保存可能な並べ替え（既定、タイトル順、最近練習した順、ベストスコア順、長さ順、追加順）、右手・左手トラック割り当てに対応。

USB & Bluetooth MIDI 対応
• クラス準拠の USB MIDI キーボードや Bluetooth LE (BLE) MIDI 電子ピアノに自動接続。Windows 11 のマルチクライアント共有と自動再接続に対応します。

完全オフライン＆プライバシー重視
• 正確さの推移グラフ、自己ベスト、練習履歴、ミスが多い小節をすべてローカルに記録。
• 履歴の CSV エクスポート、ライブラリ・履歴・設定をまとめた .zip バックアップ／復元に対応。
• 100% オフライン：アカウント・課金・広告・テレメトリ・通信は一切ありません。
• Windows 11／10 ネイティブ設計で、ライト／ダーク／コントラストテーマ、文字サイズ調整、スクリーンリーダー、多言語 UI に対応しています。
```

### What's new in 1.4.0
```text
Stavefall 1.4.0 では、8 言語ローカライズ、アクセシビリティ、オーディオ・MIDI の安定性、楽譜の精度、および練習の快適さを大幅に強化しました：
• ミスが多い小節と独立音量調整：「進捗」画面で練習モード別・全曲フィルターやミスが多い小節の一覧からワンクリックで「この小節を練習」でき、「設定」では内蔵ピアノとメトロノームの音量を個別に調整できます。
• 完全な 8 言語対応とアクセシビリティ：ショートカット一覧、遅延キャリブレーション、スクリーンリーダー読み上げ、ツールチップを全 8 言語に対応させ、ハイコントラスト表示と文字サイズ拡大を楽譜・UI 全体へ反映しました。
• 安定したオーディオと MIDI：ヘッドホンやスピーカーの抜き差し後に自動で音声出力を復旧し、滑らかなソフトリミッター、非同期の USB・Bluetooth MIDI 検出、サステインペダル処理の改善、単一インスタンスでのファイル起動に対応しました。
• 楽譜精度と誤操作防止：MusicXML の反復記号・ペダル・弱起・譜表をまたぐタイや 3 連符表記、自動運指の小節範囲のつながりを改善し、曲の削除や設定リセット時に確認ダイアログを追加しました。
```

### Product features (19)
1. ベロシティ・サステインペダル対応の低遅延ピアノ音源を内蔵し、すぐ演奏可能
2. 88 鍵フォーリングノーツ、Bravura 大譜表楽譜、リアルタイム分割表示に対応
3. 正しい鍵盤を押すまで待つ「待機モード」でマイペースに練習
4. プレイアロング開始準備：最初の鍵盤を待つ、または 0〜10 秒カウントダウンを選択可能
5. 曲中の一時停止で直前の音符・和音へ自動巻き戻し、弾き損ねた音から再開
6. 入門〜上級まで 48 曲のレベル別パブリックドメイン練習曲を収録
7. 曲ライブラリの即時検索と 8 種類の並べ替え（タイトル・最近・最高スコア・長さなど）
8. 標準 MIDI（.mid/.midi）と 1–5 運指付き MusicXML（.musicxml/.mxl/.xml）をインポート
9. ウィンドウへのドラッグ＆ドロップやエクスプローラーから直接ファイルを開く機能に対応
10. 右手・左手・両手練習、もう片方の手の自動演奏、自由なトラック割り当て
11. 25%〜150% テンポ調整、小節ループ、自動ステップアップのスピードトレーナー
12. 練習結果から苦手小節をワンクリックで反復できる「この小節をループ」
13. Perfect／Good／OK／ミス判定、コンボ・正確さ表示、色＋形状フィードバック
14. USB MIDI および Bluetooth LE (BLE) MIDI キーボードの自動接続・再接続
15. ピアノがなくても PC キーボード 2 オクターブやタッチ鍵盤で演奏できる PC ピアノ
16. 正確さ推移グラフ、自己ベスト、CSV エクスポート、.zip バックアップと復元
17. Windows 11／10 ネイティブ UI（ライト／ダーク／コントラストテーマ、文字拡大、読み上げ対応）
18. 完全オフライン＆プライベート：アカウント・サブスク・広告・通信・追跡なし
19. オフライン自動運指（PianoPlayer）：手のサイズ（XXS–XXL）に合わせた 1–5 運指を楽譜とフォーリングノーツに表示

### Search terms (7)
`ピアノ, ピアノ練習, MIDIキーボード, 楽譜, フォーリングノーツ, MusicXML, ピアノ学習`

### Screenshot captions (8)
1. 自分のペースで練習：大譜表の楽譜とフォーリングノーツが連動し、待機モードが正しい鍵盤を待ちます。
2. 内蔵ピアノ音源とリアルタイムコンボ・正確さ判定で、ダーク／ライト両テーマですぐ演奏できます。
3. 美しい Bravura 大譜表の楽譜、滑らかな小節スクロール、色と形による直感的なヒット表示。
4. 48 曲のレベル別練習曲に加え、即時検索・並べ替えや MIDI／MusicXML のドラッグ＆ドロップに対応。
5. MusicXML（.musicxml/.mxl）を読み込み、両手の 1–5 運指番号を見やすく表示します。
6. 練習後にミスの多い小節を一覧表示。「この小節をループ」で苦手をピンポイント攻略。
7. 正確さの推移と自己ベストをローカル管理。完全オフラインで CSV 出力や .zip バックアップに対応。
8. 手のサイズ（XXS–XXL）に合わせた 1–5 運指をオフライン自動運指で生成し、大譜表の楽譜とフォーリングノーツの両方に表示します。

---

## Korean (`ko-KR`)

### Short description
```text
폴링 노트, 큰보표 악보, 내장 피아노 사운드로 나만의 속도로 피아노를 배우세요. 100% 오프라인이며 구독, 계정, 광고가 없습니다. USB·블루투스 MIDI 키보드를 연결하거나 컴퓨터 키보드로 바로 연주할 수 있습니다. 대기 모드, 48개 난이도별 연습곡, 빠른 라이브러리 검색·정렬, 1–5 손가락 번호 MusicXML 및 MIDI 가져오기를 지원합니다.
```

### Description
```text
폴링 노트, 실제 큰보표 악보, 내장 저지연 피아노 사운드로 나만의 속도로 피아노를 배우세요. 100% 오프라인이며 구독, 계정, 광고가 전혀 없습니다.

USB 또는 블루투스 MIDI 키보드를 연결하거나 컴퓨터 키보드와 터치 화면으로 지금 바로 연주를 시작하세요. 첫 멜로디를 배우는 입문자부터 클래식 난곡을 연습하는 연주자까지, Stavefall은 Windows PC를 집중력 높은 피아노 연습 스튜디오로 바꿔 줍니다.

설치 즉시 연주 — 내장 피아노 오디오
• 벨로시티 강약과 서스테인 페달을 지원하는 저지연 내장 피아노 음원으로 별도 신스나 사운드폰트 설정 없이 바로 연주할 수 있습니다.
• PC 피아노(컴퓨터 키보드 2옥타브), 화면 터치/마우스 건반, 감상 모드, 스피커 없는 USB MIDI 컨트롤러에서도 즉시 소리가 납니다.
• 디지털 피아노 자체 스피커를 원한다면 언제든 피아노 스피커(MIDI 출력)로 전환할 수 있으며, 미연결 시 자동으로 내장 피아노로 전환됩니다.

내 속도에 맞춘 스마트 연습 모드
• 대기 모드: 올바른 건반이나 화음을 누를 때까지 멈춰 기다려 주어 부담 없이 악보를 익힐 수 있습니다.
• 따라 치기 시작 준비: 첫 목표 건반을 누르는 순간 곡이 시작되는 '첫 건반 입력 대기'(기본값) 또는 0~10초로 조절 가능한 '준비 카운트다운'(기본 3초)을 선택할 수 있습니다.
• 스마트 일시 정지 되감기: 곡 중간에 일시 정지하면 직전 음표·화음 위치로 자동 되감기되어 재개 시 놓친 건반을 자연스럽게 다시 연주할 수 있습니다.
• 양손·템포 집중 훈련: 오른손/왼손/양손 연습, 반대쪽 손 자동 연주, 25%–150% 속도 조절, 타임라인 마디 반복, 실수가 가장 많은 마디를 바로 반복하는 '이 마디 반복', 깔끔한 통과 후 템포를 올려 주는 속도 트레이너를 제공합니다.

폴링 노트, 큰보표 악보, 분할 보기
• 88건반 폴링 노트, Bravura 기반 큰보표 악보, 두 화면을 실시간으로 함께 보는 분할 보기를 자유롭게 전환할 수 있습니다.
• 마디 경계에서 끊김 없는 부드러운 스크롤, 음표 중앙에 맞춘 재생선, 조표 및 임시표와 함께 악보와 폴링 노트 모두에 1–5 손가락 번호를 선명하게 표시합니다.
• 오프라인 자동 운지법(PianoPlayer 기반): 7단계 손 크기(XXS–XXL)에 맞춰 모든 MIDI·MusicXML 곡의 1–5 운지법을 자동 생성하며 탐색 깊이(자동 또는 5–9), 양손/오른손만/왼손만, 전체 곡/마디 범위 지정, 기준점 유지 및 원클릭 실행 취소를 지원합니다.
• 실시간 Perfect / Good / OK / 놓침 판정과 콤보·정확도 표시, 색각 접근성을 고려한 색상+도형 피드백을 제공합니다.

48개 단계별 연습곡 + MIDI 및 MusicXML 가져오기
• 입문부터 고급까지 48개 퍼블릭 도메인 연습곡(메리의 어린 양, 환희의 송가, 엘리제를 위하여, 바흐 인벤션 1번, 쇼팽 왈츠 Op. 64 No. 2 등)을 바로 연습할 수 있습니다.
• 표준 MIDI(.mid, .midi)와 MusicXML(.musicxml, .mxl, .xml) 악보를 버튼, 창으로 드래그 앤 드롭, 또는 Windows 파일 탐색기에서 직접 열어 가져올 수 있습니다.
• 제목·파일명 즉시 검색, 저장되는 8가지 정렬(기본, 제목순, 최근 연습순, 최고 점수순, 길이순, 최근 추가순), 트랙별 오른손/왼손 지정을 지원합니다.

USB 및 블루투스 MIDI 지원
• USB MIDI 키보드와 블루투스 LE(BLE) MIDI 디지털 피아노에 자동 연결되며 Windows 11 다중 클라이언트 포트 공유와 자동 재연결을 지원합니다.

로컬 진도 관리 & 완벽한 오프라인 프라이버시
• 정확도 추이 차트, 최고 기록, 연습 이력, 실수 집중 마디를 모두 기기에 안전하게 저장합니다.
• CSV 이력 내보내기 및 라이브러리·기록·설정을 하나의 .zip 파일로 백업/복원할 수 있습니다.
• 영구 100% 오프라인: 계정, 구독, 광고, 추적, 인터넷 연결이 전혀 없습니다.
• 라이트·다크·고대비 테마, 글꼴 크기 조절, 스크린 리더, 다국어 UI를 갖춘 네이티브 Windows 11/10 앱입니다.
```

### What's new in 1.4.0
```text
Stavefall 1.4.0은 8개 언어 현지화, 접근성, 오디오·MIDI 안정성, 악보 정확도 및 연습 편의성을 대폭 강화했습니다:
• 실수 집중 마디 및 독립 볼륨 제어: 진도 화면에서 연습 모드별·전체 곡 필터와 실수가 잦은 마디를 확인하고 '이 마디 연습'으로 바로 이동할 수 있으며, 설정에서 내장 피아노와 메트로놈 볼륨을 각각 조절할 수 있습니다.
• 완전한 8개 언어 및 접근성 지원: 단축키 안내, 지연 보정, 스크린 리더 안내, 도구 설명을 8개 언어 전체로 확장하고, 실시간 Windows 고대비 캔버스와 인터페이스 글꼴 크기 조절을 개선했습니다.
• 안정적인 오디오 및 MIDI: 이어폰·스피커 연결 해제 후 자동 오디오 복구, 부드러운 소프트 리미터, 비차단 USB·블루투스 MIDI 검색, 서스테인 페달 처리 개선, 파일 탐색기 단일 인스턴스 열기를 지원합니다.
• 악보 정확도 및 안전장치: MusicXML 도돌이표·페달·못갖춘마디·보표 간 붙임줄과 셋잇단음표 표기, 자동 운지법 마디 범위 연결을 개선했으며, 곡 삭제와 설정 초기화 시 확인 대화 상자를 추가했습니다.
```

### Product features (19)
1. 벨로시티와 서스테인 페달을 지원하는 저지연 내장 피아노 사운드로 즉시 연주
2. 88건반 폴링 노트, Bravura 큰보표 악보, 실시간 분할 보기 지원
3. 올바른 건반을 누를 때까지 기다려 주는 대기 모드로 내 속도에 맞춰 학습
4. 따라 치기 시작 준비: 첫 건반 입력 대기 또는 0~10초 카운트다운 선택 가능
5. 곡 중간 일시 정지 시 직전 음표·화음으로 자동 되감기되어 놓친 음표 재연습
6. 입문부터 고급까지 48개 단계별 퍼블릭 도메인 연습곡 내장
7. 곡 라이브러리 실시간 검색 및 8가지 저장 정렬(제목, 최근 연습, 최고 점수, 길이 등)
8. 표준 MIDI(.mid, .midi) 및 1–5 손가락 번호 MusicXML(.musicxml, .mxl, .xml) 가져오기
9. 창에 드래그 앤 드롭하거나 파일 탐색기에서 MIDI·MusicXML 파일 바로 열기
10. 오른손·왼손·양손 연습, 반대쪽 손 자동 연주, 사용자 지정 트랙 분할
11. 25%–150% 템포 조절, 타임라인 마디 반복, 자동 단계 상승 속도 트레이너
12. 연습 후 실수가 가장 많은 마디를 원클릭으로 반복하는 '이 마디 반복'
13. 실시간 Perfect / Good / OK / 놓침 판정, 콤보·정확도, 색상+도형 안내
14. USB MIDI 및 블루투스 LE(BLE) MIDI 키보드 플러그 앤 플레이 및 자동 재연결
15. 피아노 없이도 컴퓨터 키보드 2옥타브나 터치 건반으로 연주하는 PC 피아노
16. 정확도 추이 차트, 최고 기록, CSV 내보내기, 원클릭 .zip 백업 및 복원
17. 라이트·다크·고대비 테마, 텍스트 크기 조절, 스크린 리더 지원 네이티브 Windows UI
18. 100% 오프라인 및 개인정보 보호 — 계정, 구독, 광고, 추적, 네트워크 연결 없음
19. 오프라인 자동 운지법(PianoPlayer): 손 크기(XXS–XXL)에 맞는 1–5 운지법을 자동 생성해 악보와 폴링 노트에 표시

### Search terms (7)
`피아노, 피아노 연습, MIDI 키보드, 악보, 폴링 노트, MusicXML, 피아노 배우기`

### Screenshot captions (8)
1. 나만의 속도로 배우기: 큰보표 악보와 폴링 노트가 동기화되며 대기 모드가 올바른 건반을 기다립니다.
2. 내장 피아노 사운드와 실시간 콤보·정확도 채점으로 다크·라이트 테마에서 즉시 연주하세요.
3. 선명한 Bravura 큰보표 악보, 부드러운 마디 스크롤, 색상과 도형으로 직관적인 피드백을 제공합니다.
4. 48개 단계별 연습곡과 실시간 검색·정렬, MIDI 및 MusicXML 드래그 앤 드롭 가져오기를 지원합니다.
5. MusicXML(.musicxml, .mxl) 악보를 불러와 양손 1–5 손가락 번호를 깔끔하게 표시합니다.
6. 연습 후 실수 집중 마디를 확인하고 '이 마디 반복'으로 어려운 구간만 빠르게 집중 연습하세요.
7. 정확도 추이와 최고 기록을 기기에 로컬 저장 — 100% 오프라인, CSV 내보내기 및 .zip 백업/복원 지원.
8. 오프라인 자동 운지법으로 손 크기(XXS–XXL)에 맞는 1–5 손가락 번호를 생성해 악보와 폴링 노트 분할 보기에서 함께 확인하세요.

---

## Spanish (`es-ES`)

### Short description
```text
Aprende piano a tu ritmo con notas descendentes, partitura en gran pentagrama y sonido de piano integrado — 100 % sin conexión, sin suscripciones, sin cuentas y sin anuncios. Conecta cualquier teclado MIDI USB o Bluetooth o empieza al instante con el teclado de tu PC. Incluye modo de espera, 48 piezas graduadas, búsqueda y ordenación instantánea e importación MIDI y MusicXML con digitación 1–5.
```

### Description
```text
Aprende piano a tu ritmo con notas descendentes, partitura real en gran pentagrama y sonido de piano integrado — 100 % sin conexión, sin suscripciones, sin cuentas y sin anuncios.

Conecta cualquier teclado MIDI por USB o Bluetooth, o empieza a tocar al instante con el teclado de tu ordenador o pantalla táctil. Tanto si estás aprendiendo tu primera melodía como si perfeccionas pasajes clásicos exigentes, Stavefall convierte tu PC con Windows en un estudio de práctica de piano enfocado y sin distracciones.

TOCA DESDE EL PRIMER SEGUNDO — AUDIO DE PIANO INTEGRADO
• Piano integrado de baja latencia con dinámica de velocidad expresiva y pedal de sustain, sin necesidad de sintetizadores externos ni soundfonts.
• Toca al instante con Piano PC (dos octavas en el teclado de tu ordenador), teclas táctiles o con ratón, modo Escuchar o un controlador MIDI USB sin altavoces.
• ¿Prefieres los altavoces de tu piano digital? Cambia a Altavoces del piano (Salida MIDI) en cualquier momento, con retorno automático al Piano integrado si no hay ningún puerto conectado.

APRENDE A TU PROPIO RITMO — MODOS DE PRÁCTICA INTELIGENTES
• Modo de espera: se detiene en cada nota o acorde hasta que pulsas las teclas correctas a la vez, tolerando una ligera anticipación e ignorando pulsaciones repetidas accidentales.
• Inicio en modo Tocar junto: elige «Esperar primera tecla» (predeterminado) para que la pieza comience al pulsar la nota o acorde inicial, o configura una cuenta atrás (0–10 segundos, 3 segundos por defecto).
• Rebobinado inteligente al pausar: si pausas a mitad de la canción, vuelve automáticamente a la última nota o acorde en o justo antes de la pausa para repetir sin esfuerzo cualquier tecla omitida.
• Dominio de manos y tempo: practica mano derecha, izquierda o ambas con reproducción automática de la otra mano, ajusta el tempo del 25 % al 150 %, crea bucles de compases en la línea de tiempo, repite tu compás más difícil con «Repetir este compás» y sube el ritmo automáticamente con el Entrenador de velocidad.

NOTAS DESCENDENTES, PARTITURA O VISTA DIVIDIDA
• Cambia en directo entre Notas descendentes sobre un teclado de 88 teclas, Partitura grabada en gran pentagrama (notación Bravura) o Vista dividida con ambas sincronizadas.
• Desplazamiento fluido entre compases con línea de reproducción centrada en cada nota, alteraciones claras y digitaciones 1–5 visibles tanto en la Partitura como en Notas descendentes.
• Digitación automática sin conexión (con tecnología de PianoPlayer): genera digitaciones 1–5 adaptadas a tu tamaño de mano (XXS–XXL) para cualquier archivo MIDI o MusicXML, con profundidad de búsqueda configurable (Automática o 5–9), ambas manos o mano individual, canción completa o rango de compases, conservación de anclas y Deshacer en un clic.
• Evaluación en tiempo real (Perfecto, Bien, OK, Omitida) con rachas de combo, precisión y formas distintas junto a colores para accesibilidad visual.

48 PIEZAS GRADUADAS + IMPORTACIÓN MIDI Y MUSICXML
• Comienza al instante con 48 piezas graduadas de dominio público desde Principiante hasta Avanzado — desde Mary Had a Little Lamb y el Himno a la Alegría hasta Para Elisa, la Invención n.º 1 de Bach y el Vals Op. 64 n.º 2 de Chopin.
• Importa partituras MIDI (.mid, .midi) y MusicXML (.musicxml, .mxl, .xml) con Importar canción, arrastrando y soltando en la ventana o abriendo archivos directamente desde el Explorador de Windows.
• Encuentra cualquier pieza al segundo con búsqueda instantánea y 8 modos de ordenación guardados, además de asignación personalizada de manos.

LISTO PARA MIDI USB Y BLUETOOTH
• Se conecta automáticamente a teclados MIDI USB y pianos digitales Bluetooth LE (BLE) MIDI con reconexión automática.

SIGUE TU PROGRESO CON PRIVACIDAD TOTAL
• Consulta tendencias de precisión, récords personales, historial de sesiones y compases con más errores.
• Exporta tu historial a CSV o crea y restaura copias de seguridad .zip completas directamente desde Configuración.
• 100 % sin conexión para siempre: sin cuentas, sin suscripciones, sin anuncios, sin telemetría y sin acceso a internet.
• Diseño nativo para Windows 11 y Windows 10 con temas Claro, Oscuro y Contraste de Windows, ajuste de texto, compatibilidad con lectores de pantalla e interfaz multilingüe.
```

### What's new in 1.4.0
```text
Stavefall 1.4.0 trae grandes mejoras en localización en 8 idiomas, accesibilidad, estabilidad de audio y MIDI, precisión musical y comodidad de práctica:
• Compases con más errores y controles de volumen: consulta en Progreso los compases donde más fallas, salta directamente con Practicar compás, filtra el historial por modo o canción completa y ajusta por separado el volumen del Piano integrado y del Metrónomo en Configuración.
• Localización completa en 8 idiomas y accesibilidad: Guía de atajos, Calibración de latencia, lectores de pantalla y sugerencias totalmente traducidos, mejor diseño RTL en árabe, alto contraste de Windows en tiempo real y escala de texto adaptable en toda la interfaz y los lienzos.
• Audio y MIDI más fiables: recuperación automática del audio al desconectar o reconectar auriculares y altavoces, limitador suave sin distorsión, detección asíncrona de MIDI USB y Bluetooth, mejor gestión del pedal de sustain y apertura en instancia única desde el Explorador de archivos.
• Precisión musical y seguridad: compatibilidad ampliada con MusicXML (repeticiones, casillas, pedales, anacrusas y ligaduras entre pentagramas), tresillos por pulso, mejor continuidad en Digitación automática y diálogos de confirmación al quitar canciones o restablecer ajustes.
```

### Product features (19)
1. Piano integrado de baja latencia con dinámica de velocidad y pedal de sustain desde el primer momento
2. Notas descendentes sobre 88 teclas, partitura Bravura en gran pentagrama o Vista dividida en directo
3. El modo de espera se detiene en cada nota o acorde hasta que pulsas las teclas correctas
4. Inicio en Tocar junto: espera tu primera tecla o usa una cuenta atrás configurable (0–10 s)
5. El rebobinado inteligente al pausar vuelve a la última nota o acorde para repetir teclas omitidas
6. 48 piezas graduadas de dominio público desde Principiante hasta Avanzado
7. Búsqueda instantánea en la biblioteca y 8 órdenes guardados (título, reciente, puntuación, duración y más)
8. Importa MIDI estándar (.mid, .midi) y MusicXML (.musicxml, .mxl, .xml) con digitación 1–5
9. Arrastra y suelta archivos en la ventana o abre MIDI y MusicXML desde el Explorador de Windows
10. Practica mano derecha, izquierda o ambas con reproducción automática de la otra mano
11. Ajusta el tempo (25 %–150 %), repite cualquier rango de compases y progresa con el Entrenador de velocidad
12. Acceso directo «Repetir este compás» tras cada sesión para practicar tu compás más difícil
13. Evaluación en tiempo real Perfecto / Bien / OK / Omitida con combos, precisión y señales de color + forma
14. Compatibilidad plug-and-play con teclados USB MIDI y Bluetooth LE (BLE) MIDI con reconexión automática
15. Modo Piano PC: toca dos octavas con el teclado del ordenador o pantalla táctil sin piano físico
16. Panel de progreso con gráfico de precisión, récords personales, exportación CSV y copia .zip
17. Diseño nativo de Windows 11/10 con temas Claro, Oscuro y Contraste, escala de texto y lectores de pantalla
18. 100 % sin conexión y privado: sin cuenta, sin suscripción, sin anuncios, sin rastreo y sin internet
19. Digitación automática sin conexión (PianoPlayer): genera digitaciones 1–5 según tu tamaño de mano (XXS–XXL) en Partitura y Notas descendentes

### Search terms (7)
`piano, aprender piano, práctica de piano, teclado MIDI, partituras, notas descendentes, MusicXML`

### Screenshot captions (8)
1. Aprende a tu ritmo: partitura en gran pentagrama y notas descendentes sincronizadas con modo de espera.
2. Toca al instante con piano integrado, combos y precisión en tiempo real en tema Oscuro o Claro.
3. Partitura Bravura nítida con desplazamiento suave entre compases y resaltado instantáneo de aciertos.
4. Empieza con 48 piezas graduadas, busca y ordena tu biblioteca o arrastra archivos MIDI y MusicXML.
5. Importa partituras MusicXML (.musicxml, .mxl) con digitaciones 1–5 claras para ambas manos.
6. Detecta los compases con más errores tras cada sesión y practícalos con «Repetir este compás».
7. Sigue tu precisión y récords en local — 100 % sin conexión, con exportación CSV y copia de seguridad .zip.
8. Genera digitaciones 1–5 sin conexión adaptadas a tu tamaño de mano (XXS–XXL) con Digitación automática y visualízalas en Partitura y Notas descendentes.

---

## French (`fr-FR`)

### Short description
```text
Apprenez le piano à votre rythme avec notes défilantes, partition sur double portée et piano intégré — 100 % hors ligne, sans abonnement, sans compte et sans publicité. Branchez un clavier MIDI USB ou Bluetooth, ou commencez tout de suite sur votre clavier d'ordinateur. Inclut le mode Attente, 48 morceaux progressifs, recherche et tri instantanés, et import MIDI + MusicXML avec doigtés 1–5.
```

### Description
```text
Apprenez le piano à votre rythme avec notes défilantes, véritable partition sur double portée et son de piano intégré — 100 % hors ligne, sans abonnement, sans compte et sans publicité.

Branchez n'importe quel clavier MIDI USB ou Bluetooth, ou jouez immédiatement au clavier d'ordinateur ou sur écran tactile. Que vous découvriez votre première mélodie ou travailliez un passage classique exigeant, Stavefall transforme votre PC Windows en studio de piano dédié et sans distraction.

JOUEZ DÈS L'OUVERTURE — AUDIO PIANO INTÉGRÉ
• Son de piano intégré à faible latence avec nuances de vélocité expressives et pédale forte, sans synthétiseur externe ni banque de sons à configurer.
• Jouez tout de suite avec Piano PC (deux octaves au clavier d'ordinateur), les touches tactiles/souris, le mode Écoute ou un contrôleur MIDI USB muet.
• Vous préférez les haut-parleurs de votre piano numérique ? Passez en Sortie MIDI à tout moment, avec bascule automatique sur le piano intégré si aucun port n'est connecté.

APPRENEZ À VOTRE RYTHME — MODES D'ENTRAÎNEMENT INTELLIGENTS
• Mode Attente : met la lecture en pause à chaque note ou accord jusqu'à ce que vous jouiez les bonnes touches ensemble, sans pression.
• Démarrage en mode Accompagnement : choisissez « Attendre la première touche » (par défaut) pour lancer le morceau dès votre première note juste, ou un compte à rebours réglable (0–10 s, 3 s par défaut).
• Retour intelligent en pause : mettre en pause en plein morceau revient automatiquement sur la dernière note ou le dernier accord pour rejouer proprement les touches manquées à la reprise.
• Maîtrise des mains et du tempo : travaillez main droite, main gauche ou deux mains avec jeu automatique de l'autre main, ajustez le tempo de 25 % à 150 %, bouclez n'importe quelle plage de mesures, ciblez votre mesure la plus difficile avec « Boucler cette mesure » et progressez automatiquement avec Progression de tempo.

NOTES DÉFILANTES, PARTITION OU VUE PARTAGÉE
• Basculez en direct entre Notes défilantes sur un clavier 88 touches, Partition gravée sur double portée (police Bravura) ou Vue partagée combinant les deux.
• Défilement fluide entre les mesures avec curseur centré sur chaque note, altérations exactes et doigtés 1–5 affichés aussi bien sur la Partition que sur les Notes défilantes.
• Doigté automatique hors ligne (propulsé par PianoPlayer) : calcule des doigtés 1–5 adaptés à votre taille de main (XXS–XXL) pour tout fichier MIDI ou MusicXML, avec profondeur de recherche réglable (Automatique ou 5–9), deux mains ou main isolée, morceau complet ou plage de mesures, conservation des repères et annulation en un clic.
• Notation en temps réel (Parfait, Bien, OK, Manquée) avec séries, précision et repères par forme et couleur pour l'accessibilité visuelle.

48 MORCEAUX PROGRESSIFS + IMPORT MIDI ET MUSICXML
• Démarrez immédiatement avec 48 morceaux progressifs du domaine public, de Débutant à Avancé — d'Au clair de la lune et l'Hymne à la joie jusqu'à La Lettre à Élise, l'Invention n° 1 de Bach et la Valse op. 64 n° 2 de Chopin.
• Importez vos partitions MIDI (.mid, .midi) et MusicXML (.musicxml, .mxl, .xml) via Importer un morceau, par glisser-déposer ou directement depuis l'Explorateur Windows.
• Retrouvez chaque pièce en une seconde grâce à la recherche instantanée, aux 8 ordres de tri enregistrés et à l'attribution personnalisée main gauche / main droite.

PRÊT POUR MIDI USB ET BLUETOOTH
• Connexion automatique aux claviers MIDI USB et pianos numériques Bluetooth LE (BLE) MIDI avec reconnexion automatique.

SUIVEZ VOS PROGRÈS EN TOUTE CONFIDENTIALITÉ
• Consultez la courbe de précision, vos records, l'historique complet et les mesures comportant le plus d'erreurs.
• Exportez votre historique en CSV, ou sauvegardez et restaurez bibliothèque, historique et paramètres dans une archive .zip.
• 100 % hors ligne pour toujours : sans compte, sans abonnement, sans pub, sans télémétrie et sans connexion internet.
• Interface native Windows 11/10 avec thèmes Clair, Sombre et Contraste élevé, mise à l'échelle du texte, lecteur d'écran et interface multilingue.
```

### What's new in 1.4.0
```text
Stavefall 1.4.0 apporte des améliorations majeures en localisation (8 langues), accessibilité, fiabilité audio et MIDI, précision musicale et confort de pratique :
• Mesures à travailler et volumes indépendants : repérez vos mesures les plus difficiles dans Progrès, lancez-les directement via Travailler cette mesure, filtrez l'historique par mode ou morceau complet et réglez séparément le volume du Piano intégré et du Métronome dans Paramètres.
• 8 langues complètes et accessibilité : Guide des raccourcis, Calibration de latence, annonces de lecteur d'écran et infobulles entièrement traduits, mise en page RTL arabe affinée, contraste élevé Windows en direct et mise à l'échelle du texte sur l'interface et les partitions.
• Audio et MIDI plus fiables : reprise automatique de l'audio après débranchement d'un casque ou haut-parleur, limiteur doux sans saturation, détection asynchrone des claviers MIDI USB et Bluetooth, meilleure gestion de la pédale forte et ouverture en instance unique depuis l'Explorateur.
• Précision musicale et sécurité : prise en charge enrichie de MusicXML (reprises, pédales, anacrouses et liaisons entre portées), triolets à la pulsation, meilleure continuité du Doigté automatique et confirmations avant de supprimer un morceau ou réinitialiser les paramètres.
```

### Product features (19)
1. Piano intégré à faible latence avec nuances de vélocité et pédale forte dès l'installation
2. Notes défilantes sur 88 touches, partition Bravura sur double portée ou Vue partagée en direct
3. Le mode Attente patiente à chaque note ou accord jusqu'à ce que vous jouiez les bonnes touches
4. Démarrage Accompagnement : attendez votre première touche ou utilisez un décompte réglable (0–10 s)
5. Retour intelligent en pause sur la dernière note ou accord pour rejouer les touches manquées
6. 48 morceaux progressifs du domaine public de Débutant à Avancé
7. Recherche instantanée dans la bibliothèque et 8 tris enregistrés (titre, récent, score, durée, etc.)
8. Import MIDI standard (.mid, .midi) et MusicXML (.musicxml, .mxl, .xml) avec doigtés 1–5
9. Glisser-déposer sur la fenêtre ou ouverture directe de fichiers MIDI et MusicXML depuis l'Explorateur
10. Entraînement main droite, main gauche ou deux mains avec jeu automatique de l'autre main
11. Tempo de 25 % à 150 %, boucles de mesures sur la chronologie et Progression de tempo automatique
12. Raccourci « Boucler cette mesure » après chaque séance pour travailler votre mesure la plus difficile
13. Évaluation en temps réel Parfait / Bien / OK / Manquée avec séries, précision et repères couleur + forme
14. Compatibilité USB MIDI et Bluetooth LE (BLE) MIDI plug-and-play avec reconnexion automatique
15. Mode Piano PC : jouez deux octaves sur clavier d'ordinateur ou écran tactile sans piano connecté
16. Tableau de progression avec courbe de précision, records, export CSV et sauvegarde/restauration .zip
17. Interface native Windows 11/10 avec thèmes Clair, Sombre et Contraste, taille du texte et lecteur d'écran
18. 100 % hors ligne et privé — sans compte, sans abonnement, sans pub, sans suivi ni accès réseau
19. Doigté automatique hors ligne (PianoPlayer) : génère des doigtés 1–5 adaptés à votre taille de main (XXS–XXL) sur Partition et Notes défilantes

### Search terms (7)
`piano, apprendre piano, entraînement piano, clavier MIDI, partition, notes défilantes, MusicXML`

### Screenshot captions (8)
1. Apprenez à votre rythme : partition sur double portée et notes défilantes synchronisées avec le mode Attente.
2. Jouez tout de suite avec le piano intégré, les séries et la précision en direct en mode Sombre ou Clair.
3. Partition Bravura précise avec défilement fluide par mesure et retours visuels couleur + forme.
4. 48 morceaux progressifs, recherche et tri instantanés et import MIDI / MusicXML par glisser-déposer.
5. Importez des partitions MusicXML (.musicxml, .mxl) avec doigtés 1–5 affichés clairement pour les deux mains.
6. Identifiez vos mesures les plus difficiles après chaque séance et lancez « Boucler cette mesure » en un clic.
7. Suivez vos progrès en local — 100 % hors ligne avec export CSV et sauvegarde complète en .zip.
8. Générez hors ligne des doigtés 1–5 adaptés à votre taille de main (XXS–XXL) grâce au Doigté automatique et affichez-les sur la Partition et les Notes défilantes.

---

## German (`de-DE`)

### Short description
```text
Lernen Sie Klavier in Ihrem eigenen Tempo mit fallenden Noten, echtem Klavier-Notenblatt und integriertem Klavierklang — 100 % offline, ohne Abo, ohne Konto und ohne Werbung. Schließen Sie ein USB- oder Bluetooth-MIDI-Keyboard an oder starten Sie sofort auf Ihrer PC-Tastatur. Inkl. Wartemodus, 48 abgestuften Übungsstücken, sofortiger Suche & Sortierung sowie MIDI- und MusicXML-Import mit 1–5 Fingersätzen.
```

### Description
```text
Lernen Sie Klavier in Ihrem eigenen Tempo mit fallenden Noten, echtem Klavier-Notenblatt und integriertem Klavierklang — 100 % offline, ohne Abo, ohne Konto und ohne Werbung.

Schließen Sie ein beliebiges USB- oder Bluetooth-MIDI-Keyboard an oder spielen Sie sofort über Ihre Computertastatur oder den Touchscreen. Ob Sie Ihre allererste Melodie lernen oder anspruchsvolle klassische Stellen trainieren: Stavefall macht Ihren Windows-PC zu einem fokussierten Klavier-Übungsstudio ohne Ablenkung.

SOFORT SPIELBEREIT — INTEGRIERTER KLAVIERKLANG
• Integrierter Klaviersynthesizer mit geringer Latenz, ausdrucksstarker Anschlagsdynamik und Haltepedal — kein externer Synth und keine Soundfonts erforderlich.
• Spielen Sie sofort mit dem PC-Klavier (zwei Oktaven auf der Tastatur), Touch-/Maustasten, Anhören-Modus oder einem lautlosen USB-MIDI-Controller.
• Lieber die Lautsprecher Ihres Digitalpianos nutzen? Wechseln Sie jederzeit auf Klavierlautsprecher (MIDI-Ausgang) — bei getrenntem Gerät springt automatisch das integrierte Klavier ein.

IN IHREM TEMPO LERNEN — SMARTE ÜBUNGSMODI
• Wartemodus: pausiert an jeder Note oder jedem Akkord, bis Sie die richtigen Tasten gleichzeitig drücken — perfekt für entspanntes Erarbeiten neuer Stücke.
• Startbereitschaft im Mitspielmodus: wählen Sie „Auf erste Taste warten“ (Standard), damit das Stück exakt bei Ihrem ersten richtigen Anschlag startet, oder einen einstellbaren Countdown (0–10 Sekunden, Standard 3 s).
• Smarter Pausen-Rücklauf: pausieren Sie mitten im Stück, springt die Wiedergabe automatisch zur letzten Note bzw. zum letzten Akkord zurück, damit verpasste Tasten beim Fortsetzen sauber nachgespielt werden können.
• Hände & Tempo meistern: üben Sie rechts, links oder beidhändig mit automatischer Begleitung der anderen Hand, Tempo 25 %–150 %, Takt-Schleifen auf der Zeitleiste, Ein-Klick-„Diesen Takt wiederholen“ nach dem Durchgang und automatischem Tempo-Trainer.

FALLENDE NOTEN, NOTENBLATT ODER GETEILTE ANSICHT
• Wechseln Sie live zwischen Fallenden Noten auf 88 Tasten, gestochen scharfem Bravura-Notenblatt (Violin- & Bassschlüssel) oder der Geteilten Ansicht mit beiden synchron.
• Butterweiches Scrollen über Taktgrenzen hinweg, notenzentrierte Positionslinie, korrekte Vorzeichen sowie 1–5 Fingersätze direkt auf Notenblatt und Fallenden Noten.
• Offline Auto-Fingersatz (powered by PianoPlayer): berechnet spielbare 1–5 Fingersätze passend zu Ihrer Handgröße (XXS–XXL) für jedes MIDI- oder MusicXML-Stück — mit Suchtiefe (Automatisch oder 5–9), Beide Hände / Nur rechte oder linke Hand, Ganzes Stück oder Taktbereich, Anker-Erhalt und Ein-Klick-Rückgängig.
• Live-Bewertung (Perfekt, Gut, OK, Verpasst) mit Kombo, Genauigkeit sowie klaren Formen zusätzlich zu Farben für optimale Lesbarkeit.

48 ABGESTUFTE STÜCKE + MIDI- & MUSICXML-IMPORT
• Starten Sie sofort mit 48 gemeinfreien Übungsstücken von Anfänger bis Fortgeschritten — von Ode an die Freude über Für Elise bis zu Bachs Invention Nr. 1 und Chopins Walzer Op. 64 Nr. 2.
• Importieren Sie Standard-MIDI (.mid, .midi) und MusicXML (.musicxml, .mxl, .xml) per Import-Button, Drag-and-drop oder direkt aus dem Windows-Explorer.
• Finden Sie jedes Stück sekundenschnell mit sofortiger Bibliothekssuche, 8 gespeicherten Sortierarten und individueller Handzuweisung.

USB- & BLUETOOTH-MIDI
• Automatische Verbindung zu USB-MIDI-Keyboards und Bluetooth LE (BLE) MIDI-Digitalpianos inkl. automatischer Wiederverbindung.

FORTSCHRITT LOKAL VERFOLGEN — 100 % PRIVAT
• Genauigkeitstrend, Bestleistungen, Verlauf und fehleranfälligste Takte komplett lokal gespeichert.
• CSV-Export des Verlaufs sowie vollständige .zip-Sicherung und -Wiederherstellung direkt in den Einstellungen.
• Dauerhaft 100 % offline: kein Konto, kein Abo, keine Werbung, keine Telemetrie und kein Internetzugriff.
• Natives Windows-11/10-Design mit Hell-, Dunkel- und Kontrastdesign, Textskalierung, Screenreader-Unterstützung und mehrsprachiger Oberfläche.
```

### What's new in 1.4.0
```text
Stavefall 1.4.0 bringt umfassende Verbesserungen bei 8-Sprachen-Lokalisierung, Barrierefreiheit, Audio- und MIDI-Stabilität, Notengenauigkeit und Übungskomfort:
• Fehler-Hotspots und Lautstärkeregler: Sehen Sie in Fortschritt Ihre fehleranfälligsten Takte, springen Sie direkt über Takt üben hinein, filtern Sie den Verlauf nach Modus oder ganzem Stück und regeln Sie Piano- und Metronom-Lautstärke getrennt in den Einstellungen.
• Vollständige 8-Sprachen- und Barrierefreiheitspflege: Tastenkürzel-Übersicht, Latenzkalibrierung, Screenreader-Ansagen und Tooltips komplett in 8 Sprachen, verfeinertes arabisches RTL-Layout, kontraststarke Live-Leinwände im Windows-Kontrastmodus und dynamische Textskalierung.
• Zuverlässiges Audio und MIDI: Automatische Audiowiederherstellung beim Ab- und Anstecken von Kopfhörern oder Lautsprechern, weicher Limiter ohne Clipping, blockierungsfreie USB- und Bluetooth-MIDI-Erkennung, sauberere Haltepedal-Steuerung und Einzelinstanz-Öffnen im Explorer.
• Musikalische Präzision und Sicherheit: Erweiterter MusicXML-Import (Wiederholungen, Pedale, Auftakte, systemübergreifende Haltebögen), Triolen-Quantisierung, flüssigere Auto-Fingersatz-Übergänge sowie Bestätigungsdialoge vor dem Entfernen von Stücken oder Zurücksetzen von Einstellungen.
```

### Product features (19)
1. Integrierter Klavierklang mit geringer Latenz, Anschlagsdynamik und Haltepedal — sofort spielbereit
2. Fallende Noten auf 88 Tasten, Bravura-Klaviernotenblatt oder geteilte Live-Ansicht
3. Wartemodus pausiert an jeder Note oder jedem Akkord, bis die richtigen Tasten gedrückt werden
4. Mitspiel-Startbereitschaft: auf erste Taste warten oder einstellbaren Countdown (0–10 s) nutzen
5. Smarter Pausen-Rücklauf springt zur letzten Note/Akkordposition zurück, um verpasste Tasten zu üben
6. 48 abgestufte gemeinfreie Übungsstücke von Anfänger bis Fortgeschritten
7. Sofortige Bibliothekssuche und 8 gespeicherte Sortierarten (Titel, zuletzt geübt, Bestwert, Dauer u. a.)
8. Importiert Standard-MIDI (.mid, .midi) und MusicXML (.musicxml, .mxl, .xml) inkl. 1–5 Fingersätzen
9. Dateien per Drag-and-drop importieren oder direkt im Windows-Explorer öffnen
10. Rechte Hand, linke Hand oder beide Hände üben — mit optionaler Automatik für die andere Hand
11. Tempo von 25 % bis 150 %, Takt-Schleifen auf der Zeitleiste und automatischer Tempo-Trainer
12. Ein-Klick-„Diesen Takt wiederholen“ nach jedem Durchgang für Ihre schwerste Stelle
13. Live-Bewertung Perfekt / Gut / OK / Verpasst mit Kombo, Genauigkeit und Farb- + Formhinweisen
14. Plug-and-play für USB-MIDI- und Bluetooth-LE-MIDI-Keyboards mit automatischer Wiederverbindung
15. PC-Klavier: zwei Oktaven auf der Computertastatur oder per Touch spielen — ganz ohne Digitalpiano
16. Fortschrittsansicht mit Genauigkeitsdiagramm, Bestleistungen, CSV-Export und .zip-Sicherung
17. Natives Windows-11/10-Design mit Hell-, Dunkel- und Kontrastmodus, Textgröße & Screenreader-Support
18. 100 % offline und privat — kein Konto, kein Abo, keine Werbung, kein Tracking, kein Internet
19. Offline Auto-Fingersatz (PianoPlayer): berechnet 1–5 Fingersätze für Ihre Handgröße (XXS–XXL) auf Notenblatt und Fallenden Noten

### Search terms (7)
`Klavier, Klavier lernen, Klavier üben, MIDI Keyboard, Notenblatt, Fallende Noten, MusicXML`

### Screenshot captions (8)
1. In Ihrem Tempo lernen: Notenblatt und fallende Noten bleiben synchron, während der Wartemodus auf Ihre Tasten wartet.
2. Sofort spielbereit mit integriertem Klavierklang, Live-Kombo und Genauigkeit im Dunkel- oder Hellmodus.
3. Gestochen scharfes Bravura-Notenblatt mit ruhigem Scrollen über Taktgrenzen und klaren Treffer-Markierungen.
4. 48 abgestufte Stücke, sofortige Suche & Sortierung sowie Drag-and-drop für MIDI und MusicXML.
5. MusicXML-Partituren (.musicxml, .mxl) mit klaren 1–5 Fingersätzen für beide Hände importieren.
6. Fehler-Hotspots nach jedem Durchgang erkennen und direkt mit „Diesen Takt wiederholen“ trainieren.
7. Genauigkeitstrends und Bestwerte lokal verfolgen — 100 % offline mit CSV-Export und .zip-Sicherung.
8. Offline Auto-Fingersatz für Ihre Handgröße (XXS–XXL): 1–5 Fingersätze live auf Notenblatt und Fallenden Noten in der Geteilten Ansicht.

---

## Arabic (`ar-SA`)

*(Upload all 8 framed Arabic RTL `1920×1080` showcase slides from `artifacts\store-screenshots\store-showcase\ar-SA\` in numbered order `01`–`08`.)*

### Short description
```text
تعلّم العزف على البيانو بالسرعة التي تناسبك مع النوتات المتساقطة، والنوتة الموسيقية المزدوجة، وصوت البيانو المدمج — بدون إنترنت 100%، وبلا اشتراك أو حساب أو إعلانات. وصّل أي لوحة MIDI عبر USB أو بلوتوث، أو ابدأ فوراً بلوحة مفاتيح الحاسوب. يتضمن وضع الانتظار، و48 مقطوعة متدرجة، وبحثاً وفرزاً فورياً للمكتبة، واستيراد MIDI وMusicXML مع ترقيم الأصابع 1–5.
```

### Description
```text
تعلّم العزف على البيانو بالسرعة التي تناسبك مع النوتات المتساقطة، والنوتة الموسيقية الحقيقية على المدرّج الكبير، وصوت البيانو المدمج — بدون إنترنت 100%، وبلا اشتراك أو حساب أو إعلانات.

وصّل أي لوحة مفاتيح MIDI عبر USB أو بلوتوث، أو ابدأ العزف فوراً باستخدام لوحة مفاتيح الحاسوب أو شاشة اللمس. سواء كنت تتعلّم لحنك الأول أو تتدرب على مقاطع كلاسيكية متقدمة، يحوّل Stavefall حاسوبك بنظام Windows إلى استوديو هادئ ومركّز لتدريب البيانو.

اعزف فوراً — صوت بيانو مدمج
• صوت بيانو مدمج منخفض الكمون بديناميكية لمس واقعية ودعم كامل لدواسة الاستدامة، دون الحاجة لأي محرك صوت خارجي.
• اعزف مباشرة باستخدام بيانو لوحة المفاتيح (أوكتافان على حاسوبك)، أو المفاتيح اللمسية، أو وضع الاستماع، أو وحدات تحكم MIDI الصامتة.
• هل تفضّل سماعات البيانو الرقمي؟ بدّل الإخراج إلى «سماعات البيانو (مخرج MIDI)» في أي وقت، مع عودة تلقائية للبيانو المدمج عند عدم اتصال منفذ خارجي.

تعلّم بإيقاعك الخاص — أوضاع تدريب ذكية
• وضع الانتظار: يتوقف عند كل نوتة أو وتر حتى تضغط المفاتيح الصحيحة معاً لتتعلم القطع الجديدة دون توتر.
• جاهزية البدء في وضع العزف المتزامن: اختر «انتظار المفتاح الأول» (الافتراضي) ليبدأ العزف لحظة ضغطك على النوتة الأولى، أو اضبط عداً تنازلياً مرناً (0–10 ثوانٍ، 3 ثوانٍ افتراضياً).
• الرجوع الذكي عند الإيقاف المؤقت: عند إيقاف المقطوعة مؤقتاً في منتصفها، يعود التشغيل تلقائياً إلى آخر نوتة أو وتر قبل نقطة التوقف لتتمكن من إعادة عزف ما فاتك بسلاسة.
• إتقان اليدين والسرعة: تدرّب باليد اليمنى أو اليسرى أو كلتيهما مع تشغيل تلقائي لليد الأخرى، وعدّل السرعة من 25% إلى 150%، وكرّر أي نطاق موازير، واضغط «تكرار هذا المازور» لمراجعة أصعب مازور، واستفد من مدرّب السرعة التلقائي.

نوتات متساقطة، نوتة موسيقية، أو عرض منقسم
• بدّل مباشرة بين النوتات المتساقطة على لوحة 88 مفتاحاً، أو النوتة الموسيقية بخط Bravura، أو العرض المنقسم الذي يجمعهما معاً في الوقت الفعلي.
• تمرير سلس بين الموازير مع مؤشر تشغيل متمركز على كل نوتة، وعلامات التحويل بدقة، وعرض أرقام الأصابع (1–5) على كلٍّ من النوتة الموسيقية والنوتات المتساقطة.
• ترقيم الأصابع التلقائي بدون إنترنت (بدعم PianoPlayer): يولّد تلقائياً ترقيم أصابع (1–5) مناسباً لحجم يدك (XXS–XXL) لأي ملف MIDI أو MusicXML، مع عمق بحث قابل للتخصيص (تلقائي أو 5–9)، وتحديد كلتا اليدين أو يد واحدة، والمقطوعة كاملة أو نطاق موازير محدد، والاحتفاظ بالترقيم الحالي كنقاط ارتكاز، والتراجع بنقرة واحدة.
• تقييم فوري (ممتاز، جيد، مقبول، فائت) مع سلاسل النجاح والدقة وإشارات واضحة بالشكل واللون معاً.

48 مقطوعة متدرجة + استيراد MIDI وMusicXML
• ابدأ فوراً بـ 48 مقطوعة متدرجة من المبتدئ إلى المتقدم — من المقطوعات التأسيسية حتى «من أجل إليز» وباخ وشوبان.
• استورد ملفات MIDI (.mid, .midi) وMusicXML (.musicxml, .mxl, .xml) عبر زر الاستيراد أو السحب والإفلات أو فتح الملفات مباشرة من مستكشف Windows.
• اعثر على أي مقطوعة في لحظة بفضل البحث الفوري في المكتبة و8 خيارات فرز محفوظة وتخصيص مسارات اليد اليمنى واليسرى.

جاهز لـ USB وبلوتوث MIDI
• اتصال تلقائي بلوحات مفاتيح USB MIDI وبيانو بلوتوث LE (BLE) MIDI مع إعادة الاتصال التلقائية.

تابع تقدمك بخصوصية تامة
• استعرض منحنى الدقة، وأفضل النتائج، وسجل الجلسات، والموازير الأكثر خطأً محلياً على جهازك.
• صدّر سجل التدريب إلى CSV، أو أنشئ واستعد نسخة احتياطية كاملة بصيغة .zip من الإعدادات.
• بدون إنترنت 100% دائماً: لا حساب، لا اشتراك، لا إعلانات، لا تتبّع، ولا اتصال بالشبكة.
• تصميم أصلي لنظام Windows 11 وWindows 10 مع دعم كامل للغة العربية وتخطيط من اليمين إلى اليسار (RTL)، والمظاهر الفاتح والداكن وعالي التباين، وتكبير النص، وقارئ الشاشة.
```

### What's new in 1.4.0
```text
يقدم Stavefall 1.4.0 ترقية شاملة في التعريب الكامل لـ 8 لغات، وإمكانية الوصول، وثبات الصوت وMIDI، ودقة النوتة الموسيقية، وراحة التدريب اليومي:
• بؤر الأخطاء ومستويات صوت مستقلة: استعرض أكثر الموازير خطأً في صفحة التقدم وانتقل إليها مباشرة بزر «تدرب على المازور»، وصفِّ السجل حسب وضع التدريب أو المقطوعات الكاملة، وتحكم في مستوى صوت البيانو المدمج والمترونوم بشكل مستقل من الإعدادات.
• تعريب كامل وإمكانية وصول محسّنة: تعريب شامل لدليل الاختصارات، ومعايرة الكمون، وإعلانات قارئ الشاشة، وتلميحات الأدوات بـ 8 لغات، مع تحسين التخطيط العربي من اليمين إلى اليسار (RTL)، ودعم التباين العالي المباشر وتكبير النص في الواجهة والنوتة.
• صوت وMIDI أكثر موثوقية: استعادة تلقائية للصوت عند فصل السماعات أو إعادة توصيلها، ومحدد صوت سلس يمنع التشويه، واكتشاف غير معطّل للوحات USB وبلوتوث MIDI، ومعالجة أدق لدواسة الاستدامة، وفتح الملفات بنسخة واحدة من مستكشف Windows.
• دقة موسيقية وأمان أكبر: دعم أوسع لملفات MusicXML (التكرارات والدواسة وموازير البداية الناقصة والربط بين المدرّجين)، وتدوين الثلاثيات بدقة، وتواصل أفضل لترقيم الأصابع التلقائي، مع نوافذ تأكيد قبل إزالة المقطوعات أو إعادة ضبط الإعدادات.
```

### Product features (19)
1. صوت بيانو مدمج منخفض الكمون بديناميكية اللمس ودواسة الاستدامة — جاهز للعزف فوراً
2. نوتات متساقطة على 88 مفتاحاً، أو نوتة موسيقية Bravura، أو عرض منقسم مباشر
3. وضع الانتظار يتوقف عند كل نوتة أو وتر حتى تعزف المفاتيح الصحيحة معاً
4. جاهزية البدء في العزف المتزامن: انتظار المفتاح الأول أو عد تنازلي قابل للتعديل (0–10 ثوانٍ)
5. الرجوع الذكي عند الإيقاف المؤقت إلى آخر نوتة أو وتر لإعادة عزف المفاتيح الفائتة
6. 48 مقطوعة متدرجة مجانية من مستوى المبتدئ إلى المتقدم
7. بحث فوري في مكتبة المقطوعات و8 أوضاع فرز محفوظة (الاسم، الأحدث تدريباً، أعلى درجة، المدة وغيرها)
8. استيراد ملفات MIDI (.mid, .midi) وMusicXML (.musicxml, .mxl, .xml) مع ترقيم الأصابع 1–5
9. اسحب الملفات وأفلتها في النافذة أو افتح MIDI وMusicXML مباشرة من مستكشف Windows
10. تدريب اليد اليمنى أو اليسرى أو كلتيهما مع تشغيل تلقائي لليد الأخرى وتخصيص المسارات
11. تحكم بالسرعة من 25% إلى 150%، وتكرار أي نطاق موازير، ومدرّب السرعة التلقائي
12. اختصار «تكرار هذا المازور» بنقرة واحدة بعد كل جلسة لإتقان أصعب مازور
13. تقييم فوري ممتاز / جيد / مقبول / فائت مع السلاسل والدقة وإشارات اللون والشكل
14. توصيل مباشر للوحات مفاتيح USB MIDI وبلوتوث LE (BLE) MIDI مع إعادة الاتصال التلقائية
15. وضع بيانو الحاسوب: اعزف أوكتافين بلوحة المفاتيح أو اللمس دون الحاجة لبيانو خارجي
16. لوحة تقدم التدريب مع منحنى الدقة وأفضل النتائج وتصدير CSV والنسخ الاحتياطي بصيغة .zip
17. تصميم Windows 11/10 أصلي بتخطيط عربي كامل (RTL) ومظاهر فاتح وداكن وعالي التباين وقارئ الشاشة
18. يعمل بدون إنترنت 100% وبخصوصية تامة — بلا حساب ولا اشتراك ولا إعلانات ولا تتبّع
19. ترقيم الأصابع التلقائي بدون إنترنت (PianoPlayer): يولّد أرقام الأصابع 1–5 وفق حجم يدك (XXS–XXL) على النوتة الموسيقية والنوتات المتساقطة

### Search terms (7)
`بيانو, تعلم البيانو, تدريب بيانو, لوحة MIDI, نوتة موسيقية, MusicXML, نوتات متساقطة`

### Screenshot captions (8)
1. تعلّم بإيقاعك الخاص: النوتة الموسيقية والنوتات المتساقطة متزامنتان مع وضع الانتظار وتخطيط عربي كامل.
2. اعزف فوراً بصوت البيانو المدمج وتقييم الدقة والسلاسل المباشر بالمظهر الداكن أو الفاتح.
3. نوتة موسيقية واضحة بخط Bravura مع تمرير سلس بين الموازير وتظليل فوري للإصابات.
4. ابدأ بـ 48 مقطوعة متدرجة مع البحث والفرز الفوري واستيراد MIDI وMusicXML بالسحب والإفلات.
5. استورد ملفات MusicXML (.musicxml, .mxl) مع عرض أرقام الأصابع 1–5 بوضوح لليدين.
6. اكتشف الموازير الأكثر خطأً بعد كل جلسة وابدأ فوراً بزر «تكرار هذا المازور».
7. تابع منحنى الدقة وأفضل النتائج محلياً — بدون إنترنت 100% مع تصدير CSV ونسخ احتياطي .zip.
8. ولّد أرقام الأصابع 1–5 بدون إنترنت بما يناسب حجم يدك (XXS–XXL) عبر ترقيم الأصابع التلقائي واعرضها معاً على النوتة الموسيقية والنوتات المتساقطة.

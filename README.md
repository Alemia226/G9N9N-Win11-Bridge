# G9N9N-Win11-Bridge

将 **Google Chromecast with Google TV 蓝牙语音遥控器（型号 G9N9N）** 变成 Windows 10/11 全功能无线控制器与语音输入外设的轻量级原生开源工具。

* **极简轻量**：单文件约 40 KB，无托盘图标隐身后台运行，开机自启。
* **30ms 低延迟按键**：基于 Windows `BTHPORT` 实时 ETW 捕获与 30ms 主动刷新，完美支持 Win11 24H2。
* **键盘 / 鼠标双模式**：长按主页键切换；鼠标模式下方向盘平滑加速移动指针，**OK 单击 = 左键，OK 双击 = 右键**。
* **全按键自主改键**：通过同目录 `keys.ini` 自由定制短按、长按与语音热键，记事本改完即可生效。
* **原生 BLE ATVV 语音解码**：内置 WinRT BLE GATT ATVV v1.0 与 IMA ADPCM 音频解码，搭配 `VB-CABLE` + `微信输入法` 实现按住黑色语音键实时语音转文字上屏。
* **休眠零轰炸省电**：遥控器休眠期间彻底静默，拿起按任意键即可自动回连。

---

## 快速上手（3 步）

### 第 1 步：蓝牙配对遥控器
1. 同时长按 G9N9N 遥控器的 **「返回（←）」+「主页（小房子）」3–5 秒**，直到正面底部小白灯闪烁。
2. 在 Windows **设置 → 蓝牙和其他设备 → 添加设备 → 蓝牙** 中连接 **`Chromecast Remote`**。
   > 台式机用户请务必插好主板自带的 Wi-Fi / 蓝牙天线，否则可能搜索不到或信号极弱。

### 第 2 步：运行一键安装脚本
1. 将发布包解压到一个**不会被误删的固定目录**（例如 `D:\Tools\G9N9N\`）。
2. 右键点击 **`1_一键安装配置（右键管理员运行）.bat`** → **以管理员身份运行**。
3. **首次安装请重启一次电脑**（让 Windows 蓝牙 ETW 注册表生效），重启后即可直接使用全部实体快捷键与鼠标模式。

### 第 3 步（可选）：开启黑色语音键实时打字
语音转文字功能需配合虚拟声卡与微信输入法协助：
1. 安装免费虚拟声卡 **[VB-CABLE Virtual Audio Device](https://vb-audio.com/Cable/)**（安装完成后系统会出现 `CABLE Input` / `CABLE Output`）。
2. 安装 **[微信输入法](https://z.weixin.qq.com/)**，打开其 **设置 → 语音输入**：
   * 麦克风选择：**`CABLE Output (VB-Audio Virtual Cable)`**
   * 按住说话快捷键设为：**`Ctrl + F5`**（可在 `keys.ini` 中自行修改为其他热键）
   * 勾选：**「快捷键全局生效」**
3. 在任意输入框按住遥控器黑色语音键说话，松手即上屏。

---

## 默认按键一览

完整可视化按键布局请直接双击打开包内的 **`3_快捷键指示图说明书.html`**。

| 按键 | 键盘模式（默认） | 鼠标模式 | 长按功能 |
| --- | --- | --- | --- |
| 方向圆盘 ↑↓←→ | 方向键（支持连发） | 平滑加速移动指针 | — |
| 中央 OK | `Enter` | 单击左键 / 双击右键 | — |
| 返回（←） | `Backspace` 退格 | `Backspace` 退格 | 长按 0.5s：`Ctrl + Z` 撤销 |
| 主页（小房子） | `Win + Tab` | `Win + Tab` | 长按 0.6s：切换键盘 / 鼠标模式 |
| 黑色语音键 | 按住说话（`Ctrl + F5`） | 同左 | — |
| 右侧音量 +/- / 静音 | 系统音量控制 | 同左 | — |
| YouTube / Netflix | `Ctrl + C` / `Ctrl + V` | 同左 | — |
| 电源（⏻） | `Esc` | `Esc` | — |
| 输入源（→]） | 媒体 播放 / 暂停 | 同左 | 长按 0.5s：`Win + Shift + S` 截图 |

---

## 自主改键（`keys.ini`）

用记事本打开程序同目录下的 `keys.ini`，按以下格式自由修改后，重新运行一次 `1_一键安装配置`（或重启电脑）即可生效：

```ini
[Keys]
Back       = Backspace
Back_Long  = Ctrl+Z
Home       = Win+Tab
Home_Long  = MouseMode
YouTube    = Ctrl+C
Netflix    = Ctrl+V
Power      = Esc
Input      = PlayPause
Input_Long = Win+Shift+S
VoiceHold  = Ctrl+F5
```

---

## 从源码自行编译（零第三方依赖）

本工具仅依赖 Windows 10/11 自带的 `.NET Framework 4.x` 编译器与系统 `WinMetadata`，无需安装 Visual Studio：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

---

## 常见问题

* **Windows Defender / 杀毒软件提示拦截？**
  个人开源工具未购买商业代码签名证书，且程序需调用底层蓝牙监听与模拟输入接口，可能触发启发式提醒。完整源码已全部公开在 `src/G9N9NKeyBridge.cs`，您可自由审阅并运行 `build.ps1` 自行编译。
* **遥控器显示「已配对 / 未连接」？**
  在系统蓝牙列表中删除 `Chromecast Remote`，同时长按遥控器「返回 + 主页」3–5 秒至白灯闪烁后重新配对即可。
* **如何彻底卸载？**
  右键以管理员身份运行 `2_一键卸载清理（右键管理员运行）.bat`，随后删除文件夹即可。

## License

[MIT License](LICENSE)

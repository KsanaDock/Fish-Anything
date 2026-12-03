# Fish Anything（言出法随）—《渔力全开》免费非商用 Mod

[English](README.md) | [简体中文](README.zh-CN.md)

**Fish Anything** 是一款面向 **《渔力全开》（How to Fish）** 的免费公开源码联机 BepInEx Mod（禁止商用）。支持在游戏内通过轮盘与自然语言实时生成 **0.05–50 米 3D 道具与巨型钓获、可行走且可枪击破坏的建筑、武器/鱼竿/炸弹换皮、天空飞行巨物**，以及 **Steam 房间联机同步换头与好友共创**，内置完整中英文界面一键切换。

---

## 核心功能

- **F11 导演轮盘（生物 · 道具 · 建造）**
  - **生物**：输入描述实时生成 0.05–50 米 3D 生物，沿用原版普通鱼、海胆滚动追击、食人鲳跳扑攻击，或**海鸥飞行（支持枪击击落并保留巨型物理刚体残骸）**。
  - **道具与装备换皮**：把手中**枪械、鱼竿或炸药**实时换皮成任意造型（如手枪/霰弹枪变香蕉，保留完整原版射速、后坐力与物理破坏）。
  - **可行走、可破坏建筑**：用 3D 冰蓝选区框瞄准陆地、开放海面或已有建筑平顶面（`[ / ]` 调尺寸，`Tab` 切整座/顶面），单座支持最多 100 个带行走碰撞的部件；支持原版枪械逐块打碎并爆出同色物理碎块与合成碎裂音效。
  - **Shift+F11 导演指令**：传送、3 秒双人手枪单挑（支持武器换皮）、Boss 换皮与零重力炸药支援。
- **下一杆自定义钓获工作台（`F8 → 本地模型工作台`）**
  - 本地网页 `http://127.0.0.1:18741/` 上传任意静态 `.glb`（或离线单图生 3D），自定义 `0.05–50 米` 尺寸与 **原版 / 稀有 / 极品炫光** 特效，下一杆咬钩直接钓起。
- **Steam 联机同步与好友共创**
  - 头套分享（`F8` 选角、`F7` 轮换、`F6` 第三人称正反预览）、道具外观、建筑碰撞与破损反馈均通过 Steam 房间点对点同步，支持房主一键开关好友共创。
- **完整中英文双语（`中文` / `English`）**
  - 启动自动识别系统语言，随时可在 **`F8`** 或 **`F10 → 导演设置`** 内一键热切换，无需重启游戏。

---

## 常用快捷键

| 按键 | 功能 |
| :--- | :--- |
| **`F11`** | 打开三瓣轮盘（**生物 / 道具 / 建造**） |
| **`Shift + F11`** | 输入导演指令（传送、手枪单挑、换头、Boss 支援等） |
| **`F10`** | 打开完整面板（创建、已有生物/道具/建筑库、**导演设置与中英文切换**） |
| **`F8`** | 角色头套菜单、房间同步/共创开关、本地 3D 钓获工作台 |
| **`F7`** | 轮换已安装头套 |
| **`F6`** | 切换第一 / 第三人称预览 |

---

## AI 导演服务配置（`F10 → 导演设置`）

支持 4 种接入方式，代码仓内**不含任何 API Key 或私人凭据**：

1. **Codex / ChatGPT**：使用本机 Codex CLI / ChatGPT 账号登录。
2. **时空码头积分（KsanaDock Credits）**：浏览器一键设备授权登录（默认统一使用 **Hydrogen** 模型）。
3. **Gemini API**：在 `%LOCALAPPDATA%\GullSync\Director\provider.env` 配置 `GEMINI_API_KEY`（或 Vertex 凭据）。
4. **OpenAI API**：在 `%LOCALAPPDATA%\GullSync\Director\provider.env` 配置 `OPENAI_API_KEY`。

---

## 从源码编译（Windows 64 位）

```powershell
dotnet build GullSync.csproj -c Release "-p:GameDir=<Steam库路径>\steamapps\common\How to Fish\How to Fish"
python tools/package_heads.py
```

---

## 许可证与素材说明

- 插件、本地工作台与脚本源码采用 **[CC BY-NC-SA 4.0（署名－非商业性使用－相同方式共享 4.0 国际许可）](https://creativecommons.org/licenses/by-nc-sa/4.0/deed.zh-hans)**（见 [LICENSE](LICENSE)）：欢迎免费下载游玩、学习与非商用二改分享，**严禁用于任何商业用途、倒卖或付费整合包**。
- 内置头套、道具库与 Windows 加载器沿用各自原始许可（CC0 1.0、CC BY 4.0、CC BY-SA 4.0、MIT），详见 `assets/*.SOURCE.md`、`assets/*.CREDIT.txt` 与 `assets/catch-library/SOURCES.md`。

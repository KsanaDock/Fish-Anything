# 外星小猫

《Alien Cat Meme》由 jinwoobox 创作，采用 Creative Commons Attribution 4.0 International 许可。[作者作品页](https://skfb.ly/pEEUu) · [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)

本次从作者提供的 ZIP 中读取 `source/model.glb` 及其嵌入贴图。游戏版由 387,228 个三角面精简为 40,839 个三角面，将原有绿色毛纹、眼睑和口鼻颜色采样到网格，并为头骨增加佩戴定位点。两根触角随头部一同运动。模型署名另存于 `alien-cat.CREDIT.txt`，供游戏显示与同步。

原始 ZIP 的 SHA-256 为 `de9e12b05910e6d602f37c8756a83c9cf437c8744bea2f3ac9da8a9332c4ef22`。在源码目录运行下列命令即可从已归档的原包重新导出。

```powershell
python tools/build_alien_cat.py '<path-to-source-asset>' --output assets/alien-cat.gull
```

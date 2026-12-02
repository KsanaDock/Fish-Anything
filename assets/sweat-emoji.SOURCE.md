# 流汗黄豆

此头像改编自 Jeremy Edelblut（jeremytoys）在 3moji 发布的《Grinning Face with Sweat》。原作和本次改编的 `sweat-emoji.gull` 均按 Creative Commons 署名－相同方式共享 4.0 国际许可分发。游戏内和点对点同步使用的署名保存在 `sweat-emoji.CREDIT.txt`。[原始 GLB](https://github.com/jeremytoys/3moji/blob/977c3ca58160f11763873ada32d8116f3d6cfe88/GLB/grinning_face_with_sweat.glb) · [作者许可原文](https://github.com/jeremytoys/3moji/blob/977c3ca58160f11763873ada32d8116f3d6cfe88/LICENSE.txt) · [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/)

游戏版沿用原作球体、眼睛、上齿、汗滴和背后的立体字样。眼睛压成较短的眯眼，嘴的上缘调平，并加上向内抬高的眉毛与露出的下排牙齿。右额汗滴放大 20%，在背后也露出蓝色轮廓。材质转换为游戏的 RGB555 调色板，改用游戏灯光为金黄色脸部着色，添加了头骨佩戴定位点。

归档的原始 GLB 共 169,152 字节，SHA-256 为 `2e75e9a3f4de815f3f370aef42b9f690f133438fc4369e35544e2074a0652187`。从项目目录使用下列命令重建。转换器使用 trimesh 4.12.2、NumPy、SciPy、Pillow，导出预览时还需要 ModernGL。

```powershell
python tools/build_sweat_emoji.py '<path-to-source-asset>' --output assets/sweat-emoji.gull
```

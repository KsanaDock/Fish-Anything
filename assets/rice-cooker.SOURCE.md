# 电饭煲

头像采用 Grab3D 的《Rice Cooker》轻量版。作者以 CC0 1.0 发布模型及贴图。[作品页](https://grab3d.com/models/food/rice-cooker/) · [原始 GLB](https://grab3d.com/dl/rice-cooker/rice-cooker-light.glb) · [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/)

游戏版将粉色锅盖固定在半开 45°，把原贴图的颜色烘焙到游戏调色板，并按锅身直径设置头部定位点。锅身正面的薄荷色面板朝向角色面朝的方向。成品保留 10,765 个三角面，共 249,624 字节。

原始 GLB 的 SHA-256 为 `89d20ac7d187fdee678fd0e4e7ec2c0519f4f7758b8730697d7b8ab10684f80f`。安装 NumPy、SciPy、Pillow 后，可从项目根目录重新导出。

```powershell
python tools/build_rice_cooker.py '<path-to-source-asset>'
```

# 汉堡

头像采用用户提供的 Grab3D《Burger》原尺寸 GLB。模型与贴图采用 CC0 1.0。[作品页](https://grab3d.com/models/food/burger/) · [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/)

游戏版保留原汉堡的整颗模型和 28,160 个三角面。芝麻、面包、芝士和蔬菜的贴图颜色烘焙到 GullSync 调色板。成品共 869,964 字节。

原始 GLB 的 SHA-256 为 `fd987a15ade432d05c07dc54c5861cc0b70fdbae14b13415633b491b86a25555`。安装 NumPy、SciPy、Pillow 和 trimesh 后，可从项目根目录重新导出。

```powershell
python tools/build_grab3d_heads.py burger '<path-to-source-asset>'
```

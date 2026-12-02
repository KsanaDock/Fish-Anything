# 仙人球

头像采用用户提供的 Grab3D《Barrel Cactus》GLB。模型与贴图采用 CC0 1.0。[作品页](https://grab3d.com/models/nature/barrel-cactus/) · [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/)

游戏版移除了沙土底座和两颗石头，保留仙人球、浅色刺和粉色花冠。贴图颜色烘焙到 GullSync 调色板，成品包含 13,072 个三角面，共 540,412 字节。

原始 GLB 的 SHA-256 为 `4b77b749d4b2604c9fed150f2e4fe1692e0fb23451213077041f349fd59299a3`。安装 NumPy、SciPy、Pillow 和 trimesh 后，可从项目根目录重新导出。

```powershell
python tools/build_grab3d_heads.py barrel-cactus '<path-to-source-asset>'
```

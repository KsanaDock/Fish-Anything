# 口令道具资产来源

`apple`、`burger`、`kettle`、`tire`、`ufo`、`blue-fish` 和 `bomb-fish` 均为本项目原创程序化网格。未使用外部模型、贴图或游戏资源，随 [MIT 许可](LICENSE.txt) 发布。造型可由 [生成脚本](../../tools/build_catch_library.py) 导出为 GLB。随包的 GUL1 文件由 FishDesk 的 GLB 转换器生成，保留顶点颜色。

`health-potion` 和 `oak-tree` 来自 CCORE 的 [ThreeJS-3D-GLB-Assets](https://huggingface.co/datasets/ccore/ThreeJS-3D-GLB-Assets)，版本 `276821245d5714b95571465569ed5b844ac6adc7`。该版资产由各条示例中的 Three.js 场景代码导出。上游在其持有权利的范围内按 [MIT 许可](CCORE-LICENSE.txt) 发布。已检查两件所选 GLB，均只含内嵌几何和颜色，无图像资源或外部缓冲区。原始场景仅引用 Three.js 模块，随包资产为转换后的静态网格。转换后从药水网格移除了 36 个退化三角形。

| 库内 ID | 原始条目 | 输入 GLB SHA-256 |
| --- | --- | --- |
| `health-potion` | meshes/train 4 · `asset-000006` · Health potion | `deb3c39846c3a1bb91d122556d23cac2f92268f3260aea6db96b16ccda9928e3` |
| `oak-tree` | meshes/train 6 · `asset-000008` · Oak tree | `c506a0a099b913ed41744d1a6bdc917325137a434aa2c7d81ab41eef031eea92` |

其余以 `ccore-` 开头的条目也来自同一版本的 CCORE。随包的 `semantic-catalog.json` 记录每项的原始资产 ID、类别、输入 GLB 校验值和转换时省略的非三角形图元数量。导入先读取原始 GLB 并检查资源内嵌，再用 FishDesk 转换为静态顶点色网格。模型的英文检索描述来自原始标题及用户提示词，另附简体中文名称和摘要。

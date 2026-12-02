# 奶蛙头套

面部比例参考奶蛙应用官网的待机形象和狂笑动作。待机图中的虹膜呈黄绿色，瞳孔圆而黑，两眼位于头部两侧。狂笑时眼睛眯起，嘴张成上宽下窄的形状。这个静态头套组合了睁眼和张嘴的两个表情，便于从远处辨认。[奶蛙应用](https://milkyfrog.com/) · [待机形象](https://static.milkyfrog.com/assets/mf-poster-a73129b5.jpg) · [狂笑动作参考](https://static.milkyfrog.com/assets/mf-stream-90303387e2.mp4)

模型由项目的 [build_nai_wa.py](../tools/build_nai_wa.py) 从曲面和截面生成，具有完整后脑、侧脸、独立眼球表面和向内延伸的口腔。没有导入参考图的像素、视频片段或第三方模型。此文件是团队原型的非官方同人造型；公开使用该角色形象的授权未核实。

生成环境使用 Python 3、NumPy 和 SciPy。从项目目录运行 `python tools/build_nai_wa.py`，可用 `--output <路径>` 指定输出文件。头套正面朝 +Z，底部位于 Y=0，高度为 1，X/Z 包围盒居中。模型的姿态由游戏原人物的头部驱动。

`nai-wa.gull` 含 16,722 个顶点、29,841 个三角面，大小为 625,656 字节。SHA-256 为 `a35ad1b4103d5f806a9a86f41a5f490270a04cf1fb61ef69067f04a3990c6891`。


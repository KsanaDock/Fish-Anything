# GullSync 本机语义搜索

解压 Windows x64 的语义搜索 ZIP，双击 **启用语义搜索.cmd** 安装。新版 MOD 在房主的 F10 面板需要语义检索时直接启动这个服务。精确道具名仍由游戏内的词库优先处理。

程序、文本编码器和预编译索引一起保存在 `%LOCALAPPDATA%\GullSync\SemanticSearch`。搜索在本机 CPU 上执行，模型和口令不会发送到网页或外部 API。同房成员可以通过原有功能接收已召唤的道具外观。

F10 生成档案会与内置道具及已配置的 CCORE 数据一起参与语义检索。新档案保存后按名称和原描述更新索引，召唤时从游戏的本机档案读取模型。

## 启用完整 CCORE 搜索

把包含 `meshes` 和 `previews` 文件夹的 CCORE 数据集目录拖到 **启用语义搜索.cmd** 上。安装器会记录数据集目录，下次安装会沿用这条路径。配置完成后，F10 可以搜索 3,918 个 CCORE 资产和 9 件原有道具。未配置数据集时，F10 搜索内置的 72 件道具。

选中资产时，服务从本地 Parquet 提取模型，转换成游戏可用的静态外观并缓存在 `%LOCALAPPDATA%\GullSync\SemanticAssetCache`。预览也按需读取。遇到无法转换的网格时，面板会提示选择其他候选。

## 模型与运行时

- [multilingual-e5-small 官方模型](https://huggingface.co/intfloat/multilingual-e5-small)，MIT。
- [ONNX INT8 转换版](https://huggingface.co/Xenova/multilingual-e5-small/tree/761b726dd34fb83930e26aab4e9ac3899aa1fa78/onnx)，随附 `model/E5-LICENSE.txt`。模型和分词器都由 `prepare_runtime.py` 固定版本及 SHA-256。下载发生在组装发布包时。
- [Python 3.12.10 Windows x64 嵌入版](https://www.python.org/downloads/release/python-31210/)，其余组件的来源、版本和许可证保存在各包的 `.dist-info` 目录。

从项目根目录运行 `python semantic-search/build_full_catalog.py` 重建全量索引，运行 `python tools/prepare_ccore_asset_store.py` 重建资产位置表，并用 Windows PowerShell 运行 `semantic-search/Build-AssetConverter.ps1` 编译转换器。可用 `python semantic-search/search_service.py build assets/catch-library/semantic-catalog.json` 更新内置库索引。查询使用 `POST /search`，传递 JSON 字段 `query`。

重建中英双语全量索引时，给 `build_full_catalog.py` 加上 `--translations bin/full-semantic-index/translations-zh.json`。开发时可通过 `translate_full_catalog.py` 生成这份翻译缓存，已安装的搜索服务直接使用预编译索引。

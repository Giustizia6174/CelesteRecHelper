# 媒体工具

把 `ffmpeg.exe` 和 `ffprobe.exe` 放在本目录，构建脚本会随 Worker 复制到成品目录。也可以用 `--ffmpeg` / `--ffprobe` 参数、`CELESTE_REC_FFMPEG` / `CELESTE_REC_FFPROBE` 环境变量或 PATH 指定。二进制文件不进 git。

缺少工具时，相关集成测试标为跳过；实际运行时报错。

本机使用 FFmpeg 9.0.2（GyanD essentials build），许可见 `ffprobe-LICENSE.txt`。
- 下载：https://ffmpeg.org/download.html
- 构建来源：https://github.com/GyanD/codexffmpeg/releases/tag/9.0.2

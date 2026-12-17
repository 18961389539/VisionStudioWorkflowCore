# 测试图片生成脚本

用于重建 `samples/test_images/` 中的合成测试图片。脚本保留了生成时的固定随机种子，重复运行会得到相同结果（除 OpenCV 版本差异带来的像素级浮动）。

## 前置条件

- Python 3 + `opencv-python` + `numpy`
- PowerShell 5.1+，且已执行过 `dotnet restore`（脚本通过 NuGet 缓存加载 ZXing.Net 0.16.11 生成二维码/条码）

## 使用

```powershell
./scripts/test-images/generate-all.ps1
```

也可以单独运行某个批次，例如只重建第二批：

```powershell
./scripts/test-images/gen2_codes.ps1   # 先生成 _work/ 下的条码底图
python ./scripts/test-images/gen2_images.py
```

## 说明

- `gen1_*`、`gen2_*`、`gen3_*`、`gen4_*` 分别对应后续追加的四批图片；第一批基础夹具（标准棋盘格、基准表面、模板轮廓等）作为固定素材保留，不由这些脚本重建。
- `gen4_images.py` 只生成 ChArUco 边界回放样本（镜面反光、局部遮挡、倾斜小板）；同一批图片的 SHA-256 记录在 `samples/test_images/charuco-replay-manifest.json`，供 `image.load` 的 `pathMode=manifest` 按顺序回放并核验内容未被替换。
- `_work/` 只存放条码底图等中间产物，已加入 `.gitignore`。
- 重新生成后请运行 `TestImageDatasetTests`。若新增、删除或重命名了图片，必须同步更新 `samples/test_images/manifest.json`，否则数据集校验会失败。

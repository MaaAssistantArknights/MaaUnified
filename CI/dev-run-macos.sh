#!/usr/bin/env bash
# 本地开发用：构建 MAAUnified -> 同步运行时（不覆盖 resource）-> 打包可签名的 .app -> 运行。
#
# 为什么不是直接跑 publish/bin/MAAUnified：
#   macOS 系统通知按主 bundle 标识识别发送方，裸可执行文件没有 bundle 标识，
#   UNUserNotificationCenter 会抛无法捕获的 Objective-C 异常，因此必须以 .app 运行。
#
# 为什么不直接 cp -a install/. publish/：
#   install/resource 来自仓库 resource，无条件覆盖会把应用内更新的 publish/resource 回退。
#   本脚本只在 publish/resource 缺失时播种一次。
#
# 用法：
#   bash src/MAAUnified/CI/dev-run-macos.sh                 # 构建并运行
#   bash src/MAAUnified/CI/dev-run-macos.sh --no-build      # 只重新打包并运行
#   bash src/MAAUnified/CI/dev-run-macos.sh --arch=x64      # 指定架构
#   bash src/MAAUnified/CI/dev-run-macos.sh --sync-repo-resource  # 运行前把 publish/resource 同步回仓库
#   bash src/MAAUnified/CI/dev-run-macos.sh --package-only  # 只构建打包，不启动（可双击 .app 运行）
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/../../.." && pwd)"

arch="$(uname -m)"
no_build=false
package_only=false
sync_repo_resource=false
passthrough=()

usage() {
  sed -n '2,20p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

for arg in "$@"; do
  case "$arg" in
    --arch=arm64) arch="arm64" ;;
    --arch=x64) arch="x86_64" ;;
    --no-build) no_build=true ;;
    --package-only) package_only=true ;;
    --sync-repo-resource) sync_repo_resource=true ;;
    -h | --help)
      usage
      exit 0
      ;;
    *)
      passthrough+=("$arg")
      ;;
  esac
done

case "$arch" in
  arm64) rid="osx-arm64" ;;
  x86_64) rid="osx-x64" ;;
  *)
    echo "不支持的架构：${arch}（可用 --arch=arm64 / --arch=x64）" >&2
    exit 1
    ;;
esac

publish_dir="$repo_root/publish"
install_dir="$repo_root/install"
app_dir="$publish_dir/MAAUnified.app"
macos_dir="$app_dir/Contents/MacOS"
bundle_id="com.MaaAssistantArknights.MaaUnified"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "该脚本仅用于 macOS。" >&2
  exit 1
fi

if [[ ! -d "$install_dir" ]]; then
  echo "缺少 ${install_dir}，请先按 docs 构建 MaaCore 运行时。" >&2
  exit 1
fi

mkdir -p "$publish_dir"

if [[ "$no_build" == false ]]; then
  echo "==> 构建 MAAUnified（Debug / ${rid}）"
  AVALONIA_TELEMETRY_OPTOUT="${AVALONIA_TELEMETRY_OPTOUT:-1}" \
    dotnet publish "$repo_root/src/MAAUnified/App/MAAUnified.App.csproj" \
    -c Debug -r "$rid" --self-contained true -o "$publish_dir/bin"
fi

if [[ ! -x "$publish_dir/bin/MAAUnified" ]]; then
  echo "未找到 $publish_dir/bin/MAAUnified，请去掉 --no-build 重新构建。" >&2
  exit 1
fi

# resource 只在缺失时播种：应用内资源更新写的是 publish/resource，不能被构建覆盖。
if [[ -d "$publish_dir/resource" ]]; then
  echo "==> 保留已有 publish/resource（不覆盖，避免资源更新回退）"
else
  echo "==> 首次播种 publish/resource"
  rsync -a "$install_dir/resource/" "$publish_dir/resource/"
fi

echo "==> 同步运行时库（排除 resource/）"
rsync -a --exclude 'resource/' "$install_dir/" "$publish_dir/"

if [[ "$sync_repo_resource" == true ]]; then
  echo "==> 把 publish/resource 同步回仓库 resource/"
  rsync -a --delete "$publish_dir/resource/" "$repo_root/resource/"
fi

echo "==> 打包 $app_dir"
rm -rf "$app_dir"
mkdir -p "$macos_dir" "$app_dir/Contents/Resources"
rsync -a "$publish_dir/bin/" "$macos_dir/"

shopt -s nullglob
dylibs=("$publish_dir"/*.dylib)
headers=("$publish_dir"/Asst*.h "$publish_dir"/MaaCore.h)
shopt -u nullglob
if (( ${#dylibs[@]} )); then
  cp -a "${dylibs[@]}" "$macos_dir/"
fi
if (( ${#headers[@]} )); then
  cp -a "${headers[@]}" "$macos_dir/"
fi

cat > "$app_dir/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>en</string>
  <key>CFBundleExecutable</key>
  <string>MAAUnified</string>
  <key>CFBundleIdentifier</key>
  <string>${bundle_id}</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>MAAUnified</string>
  <key>CFBundleDisplayName</key>
  <string>MAAUnified</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>1.0.0</string>
  <key>CFBundleVersion</key>
  <string>1.0.0</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.3</string>
  <key>NSHighResolutionCapable</key>
  <true/>
</dict>
</plist>
PLIST

# ad-hoc 签名足够解锁本地通知（NSUserNotificationCenter 兜底路径）；
# 要使用 UNUserNotificationCenter 需 Developer ID 签名。
echo "==> ad-hoc 签名"
codesign --force -s - "$app_dir" >/dev/null 2>&1 || codesign --force --deep -s - "$app_dir"
codesign --verify --strict "$app_dir" >/dev/null 2>&1 || echo "警告：签名校验未通过，通知可能不可用。" >&2

# .app 默认把运行时根切到 ~/Library/Application Support/MAAUnified；
# 这里指回 publish/，让资源更新、配置与调试日志都留在本地 publish 目录。
export MAA_UNIFIED_RUNTIME_ROOT="$publish_dir"
# 开发版没有 MAAUnified-* 发布资产可解析，启动更新检查必然失败；这里整体跳过。
export MAA_UNIFIED_SKIP_UPDATE_CHECK=1

if [[ "$package_only" == true ]]; then
  echo "==> 已打包：$app_dir"
  echo "==> 双击运行时请自行设置 MAA_UNIFIED_RUNTIME_ROOT=${publish_dir}，否则使用 ~/Library/Application Support/MAAUnified"
  exit 0
fi

echo "==> 运行时根目录：$MAA_UNIFIED_RUNTIME_ROOT"
echo "==> 启动更新检查：已跳过（MAA_UNIFIED_SKIP_UPDATE_CHECK=1）"
echo "==> 系统通知：provider 预期为 ns-user-notification-center（ad-hoc 签名走 legacy 兜底）"
echo "==> 启动 MAAUnified"
exec "$macos_dir/MAAUnified" ${passthrough[@]+"${passthrough[@]}"}

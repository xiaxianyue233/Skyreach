# Shorekeeper 跨机配置包

本目录保存已清洗本机路径与个人隐私的 Skyreach 定制配置，用于在另一台 Windows PC 上快速还原守岸人桌宠、语音克隆音色、热词表与人设指令。

## 包含内容

- `config.template.json`：通用偏好配置（默认模型、旁路对话、audio.cpp TTS 参数、热词集束搜索、守岸人语音克隆文案等；已去除本机会话 ID、多屏窗口坐标、显卡/麦克风设备名与绝对路径）
- `AGENTS.md`：守岸人说话人设与语音断句规范、模型调用授权、常用术语
- `stt-hotwords.txt`：本地语音识别热词加权与同音纠错表
- `voice-samples/shorekeeper-ref-14s.wav`：守岸人 14 秒声音克隆参考音频
- 最新桌宠资源位于仓库 `assets/pets/shorekeeper-solaris/`（默认内置桌宠）与 `assets/pets/agy-christmas/`

## 在另一台 PC 上使用

1. 拉取仓库代码：
   ```powershell
   git clone https://github.com/xiaxianyue233/Skyreach.git
   cd Skyreach
   ```

2. 一键同步配置、参考音频与最新桌宠动作（默认写入 `%APPDATA%\Skyreach`）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\apply-profile.ps1
   ```
   - 如果使用便携数据目录（例如 `D:\Skyreach\data`），指定 `-ConfigDir`：
     ```powershell
     powershell -ExecutionPolicy Bypass -File tools\apply-profile.ps1 -ConfigDir "D:\Skyreach\data"
     ```
   - 如果需要覆盖目标机器上已有的 `AGENTS.md` 和 `stt-hotwords.txt`（会自动先备份），加上 `-Force`：
     ```powershell
     powershell -ExecutionPolicy Bypass -File tools\apply-profile.ps1 -Force
     ```

3. 构建并运行（或直接使用 GitHub Actions 产出的安装包）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\build-release.ps1 -SkipSetup
   ```

> **说明**：脚本会自动保留目标 PC 自己的会话记录、窗口位置、麦克风/显卡选择以及远端密钥；`audio.cpp` 大体积 TTS 模型和本地 STT 模型需在新 PC 的 Skyreach 设置界面按需点击下载。

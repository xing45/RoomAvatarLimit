# RoomAvatarLimit

gogh mod：**提高房间里「副形象」的放置上限**（默认 50，原版 1），并让没装 mod 的玩家也能看到（进房时逐条 `Upsert` 重发）。

- 配置：`[RoomAvatarLimit]` → `MaxSubAvatars`（默认 50）
- 安装：`RoomAvatarLimit.dll` → `<gogh>\Mods\`（MelonLoader 0.7.x）
- 构建：`dotnet build -c Release -p:GameDir="<gogh 安装目录>"`

文件：`Core.cs` · `RoomAvatarLimit.csproj`

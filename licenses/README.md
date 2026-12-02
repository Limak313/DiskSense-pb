# 第三方许可证

发行包的本目录包含依赖随附的许可证和声明。DiskSense 自身的 MIT 许可证位于发行包根目录。

以下文件取自对应 NuGet 包记录的上游源码版本：

- [Microsoft.Data.Sqlite 的 MIT 许可证](https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/efcore/LICENSE.txt)
- [SQLitePCLRaw 的 Apache 2.0 许可证和声明](https://github.com/ericsink/SQLitePCL.raw/tree/ed046114d5a30534e13294d94d78eb73de896ad4)
- [YamlDotNet 和 libyaml 的 MIT 许可证](https://github.com/aaubry/YamlDotNet/tree/748334a8fa7c227740018b284b71ad95cc6b7fc7)

`tools/publish.ps1` 还会从实际还原的 NuGet 包复制 .NET、Windows Desktop、CommunityToolkit.Mvvm 和 SQLite 随附的许可文件。

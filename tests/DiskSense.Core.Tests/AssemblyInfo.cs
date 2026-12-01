using Xunit;
using Xunit.Sdk;
using Xunit.v3;

// 测试类之间共享同一块物理磁盘。并行跑时，别的类在写几万个文件（Perf 哨兵、并发压力）
// 会让本类的目录 mtime 读数与耗时断言互相污染：实测全量并行跑时
// SnapshotIncrementalTests 的 rescan_dirs 断言偶发 1→2/3（目录 mtime 的惰性提交
// 让 stored 与 fresh 相差最高 62s），而单跑同一用例必过。
// 串行执行换取确定性，代价是整套时间变长——比红绿随机更划算。
// xunit v3 4.0 起旧的 CollectionBehavior(DisableTestParallelization) 已停用，
// 统一改用 Parallelization 特性；ParallelMode.None 等价于完全串行。
[assembly: Parallelization(Mode = ParallelMode.None)]

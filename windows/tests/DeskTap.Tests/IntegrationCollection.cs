using Xunit;

namespace DeskTap.Tests;

/// <summary>
/// 集成测试共享集合：这些测试依赖进程级 DESKTAP_DATA_DIR 环境变量与随机端口，
/// 必须串行执行（xUnit 不同类默认并行，会互相踩环境变量）。
/// </summary>
[CollectionDefinition("Integration", DisableParallelization = true)]
public sealed class IntegrationCollection
{
}

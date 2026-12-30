namespace TaVms.Install;

/// <summary>Explicit limits of the installation-scoped PostgreSQL and RabbitMQ infrastructure
/// (plan 47c section 1). The server settings are rendered into every platform's infrastructure
/// configuration and the per-contour limits are applied by <see cref="InfrastructureProvisioner"/>
/// to each database role and broker user, so one contour cannot exhaust the shared infrastructure
/// of the installation.</summary>
public static class InfrastructureLimits
{
  /// <summary>PostgreSQL server connection ceiling of one installation (the server default of
  /// 100 is below the sum of a Site and several Node slots).</summary>
  public const int PostgresMaxConnections = 200;

  /// <summary>Connection limit of each contour's database role (one role per database).</summary>
  public const int PostgresRoleConnectionLimit = 40;

  /// <summary>RabbitMQ per-user connection and channel limits of each contour's broker user.</summary>
  public const int RabbitMqUserMaxConnections = 40;
  public const int RabbitMqUserMaxChannels = 100;

  /// <summary>Broker resource watermarks: a contour that floods its queue stops publishers at
  /// 40% of the broker's RAM and at 1 GiB of free disk rather than filling the host.</summary>
  public const string RabbitMqVmMemoryHighWatermarkRelative = "0.4";
  public const string RabbitMqDiskFreeLimitAbsolute = "1GB";

  /// <summary>Server-setting lines shared by the RabbitMQ configuration of every platform.</summary>
  public static IReadOnlyList<string> RabbitMqBrokerConfigLines() =>
  [
    $"vm_memory_high_watermark.relative = {RabbitMqVmMemoryHighWatermarkRelative}",
    $"disk_free_limit.absolute = {RabbitMqDiskFreeLimitAbsolute}",
  ];

  // RabbitMQ's distribution listener otherwise picks a random port despite the -kernel flags
  // being present in the Erlang argument list, leaving the planned erlang-distribution port
  // unbound and another socket outside the plan. Cuttlefish maps these keys to kernel
  // inet_dist_listen_min/max and inet_dist_use_interface in the generated advanced config.
  public static IEnumerable<string> RabbitMqDistributionConfigLines(int distributionPort) =>
  [
    $"distribution.listener.port_range.min = {distributionPort}",
    $"distribution.listener.port_range.max = {distributionPort}",
    "distribution.listener.interface = 127.0.0.1",
  ];
}

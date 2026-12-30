namespace OiGame.Monitoring;

// Only the test assembly understands the historical XML / JSON recordings.
internal interface IJsonMonitoringProvider : IMonitoringProvider
{
    string ReadInventoryXml();
    string ReadSensorsJson();
    HardwareInventory IMonitoringProvider.ReadInventory() => InventoryParser.Parse(ReadInventoryXml());
    MonitoringSnapshot IMonitoringProvider.ReadSnapshot(HardwareInventory inventory) =>
        new SensorMapper().Map(inventory, ReadSensorsJson(), DateTimeOffset.UtcNow, SourceName, IsSynthetic);
}

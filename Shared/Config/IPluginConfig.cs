using System.Collections.Generic;
using System.ComponentModel;

namespace Shared.Config;

public interface IPluginConfig : INotifyPropertyChanged
{
    // Enables the plugin
    bool Enabled { get; set; }

    double ConcealDistance { get; set; }
    int ConcealInterval { get; set; }
    double RevealDistance { get; set; }
    int RevealInterval { get; set; }
    ProductionConcealmentMode ProductionConcealment { get; set; }
    int OfflineCompensationMaxHours { get; set; }
    double OfflineCompensationMaxSeconds { get; set; }
    double OfflineRecordingMaxSeconds { get; set; }
    double ProductionBoostLevel { get; set; }
    double MaxBoostHours { get; set; }
    bool ConcealPirates { get; set; }
    bool RemoteControlKeepAliveAction { get; set; }
    double DynamicConcealQueryInterval { get; set; }
    double DynamicConcealScanInterval { get; set; }
    List<string> ExcludedSubtypes { get; set; }
    List<DynamicConcealmentRule> DynamicConcealment { get; set; }
}

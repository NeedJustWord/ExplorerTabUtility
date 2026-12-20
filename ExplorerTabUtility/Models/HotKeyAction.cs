using System.Text.Json.Serialization;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Models;

/// <summary>Names and descriptions: texts "HotKeyAction.*" in the language files</summary>
[JsonConverter(typeof(HotKeyActionJsonConverter))]
public enum HotKeyAction
{
    Open,
    Duplicate,
    ReopenClosed,
    OpenTabSet,
    TabSearch,
    NavigateBack,
    NavigateUp,
    NavigateForward,
    SetTargetWindow,
    ToggleWinHook,
    ToggleReuseTabs,
    ToggleVisibility,
    DetachTab,
    SnapRight,
    SnapLeft,
    SnapUp,
    SnapDown
}
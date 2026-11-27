namespace MAAUnified.App.ViewModels.Settings;

/// <summary>
/// One settings-page navigation entry. <see cref="Key"/> is the MAAUnified section key, which is
/// also used for the anchor and localization lookups.
/// </summary>
public sealed class SettingsSectionViewModel
{
    public SettingsSectionViewModel(string key, string displayName)
    {
        Key = key;
        DisplayName = displayName;
    }

    public string Key { get; }

    public string DisplayName { get; }
}

using Reqnroll.IdeSupport.VisualStudio.Wizards.UI.ViewModels.WizardDialogs;


// Ported from Reqnroll.VisualStudio\UI\ViewModels\UpgradeDialogViewModel.cs
namespace Reqnroll.IdeSupport.VisualStudio.Wizards.UI.ViewModels;

/// <summary>View model for the upgrade dialog, presenting the changelog since the previously installed version.</summary>
public class UpgradeDialogViewModel : WizardViewModel
{
    /// <summary>Markdown heading template for the changes page; "{newVersion}" is replaced with the new version string.</summary>
    public const string UPGRADE_HEADER_TEMPLATE = """
        # Reqnroll Extension for Visual Studio Updated to v{newVersion}

        Please have a look at the changes since the last installed version.

        """;

    /// <summary>Markdown heading for the "join the community" page.</summary>
    public const string COMMUNITY_INFO_HEADER = """
        # Join the Reqnroll community!

        """;

    /// <summary>Where the extensions' privacy policy is published.</summary>
    public const string PRIVACY_POLICY_URL = "https://github.com/reqnroll/Reqnroll.IdeSupport/blob/main/PRIVACY.md";

    /// <summary>Markdown section on telemetry and privacy, shown on the "join the community" page.</summary>
    public const string PRIVACY_INFO_TEXT = $"""
        ## Telemetry and privacy

        The extension sends anonymous usage data to help us improve it. Our
        [privacy policy]({PRIVACY_POLICY_URL}) explains what we collect, what we don't,
        and how to turn it off.
        """;

    /// <summary>Full Markdown text for the "join the community" page.</summary>
    public const string COMMUNITY_INFO_TEXT = COMMUNITY_INFO_HEADER +
        """
        Reqnroll is an independent project that is owned and supported by the community.

        If you find a bug or an issue with the Reqnroll Visual Studio extension, please 
        report it on GitHub: https://github.com/reqnroll/Reqnroll.IdeSupport/issues.

        For all other communication (questions, feature suggestions, discussions), please 
        use the GitHub discussion board: https://github.com/reqnroll/Reqnroll/discussions
        our our [Discord server channel](https://go.reqnroll.net/discord-invite).

        Further contact details can be found on our website: https://reqnroll.net/contact/.


        """ + PRIVACY_INFO_TEXT;

#if DEBUG
    /// <summary>Sample data used by the WPF designer.</summary>
    public static UpgradeDialogViewModel DesignData = new("1.0.99",
        """
        $# v1.0.1 - 2019-02-27

        $## Bug fixes:

        * CreatePersistentTrackingPosition Exception / Step navigation error (#3)
        * .NET Core Bindings: Unable to load BoDi.dll (temporary fix)

        """.Replace("$#", "#"));
#endif

    /// <summary>Creates the view model with the "changes" and "community" pages for the given new version/changelog.</summary>
    public UpgradeDialogViewModel(string newVersion, string changeLog) : base("Close", "Reqnroll Extension for Visual Studio Updated",
        new MarkDownWizardPageViewModel("Changes") { Text = GetChangesText(newVersion, changeLog) },
        new MarkDownWizardPageViewModel("Community") { Text = COMMUNITY_INFO_TEXT })
    {
    }

    private static string GetChangesText(string newVersion, string changeLog)
    {
        changeLog = Regex.Replace(changeLog, @"^#+\s", m => "#" + m.Value, RegexOptions.Multiline);
        return UPGRADE_HEADER_TEMPLATE.Replace("{newVersion}", newVersion) + Environment.NewLine + changeLog;
    }
}

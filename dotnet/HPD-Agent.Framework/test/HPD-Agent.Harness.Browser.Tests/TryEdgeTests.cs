using System.Diagnostics;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>For now: which switch keeps Edge alive on Windows on ARM.</summary>
public sealed class TryEdgeTests(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task Which()
    {
        Skip.If(System.Environment.GetEnvironmentVariable("HPD_TRY_EDGE") != "1", "only where it ends by itself");
        const string Hijack = ",msEdgeDetectBookmarkHijacking,msLocalBookmarkHijackingDetection,msLog3PSoftwareHijackingState,msPCMHijackingPatchNTPFuncDetected";
        const string All = ",msAppDormancyAndPinned,msArbitrationServiceEdgeDefaultBrowserCampaign,msBrowserLaunchAnotherAppPinnedSiteTrigger,msBrowserLaunchDesktopShortcutTrigger,msBrowserLaunchPinnedSiteUserTrigger,msBrowserLaunchProtocolPinnedSitesTrigger,msBrowserLaunchProtocolTaskbarFeedsTrigger,msBrowserLaunchStartMenuPinnedSiteTrigger,msBrowserLaunchStartMenuTrigger,msBrowserLaunchTaskbarJumplistRecentlyClosedTrigger,msBrowserLaunchTaskbarJumplistTopSitesTrigger,msBrowserLaunchTaskbarPinnedSiteTrigger,msBrowserLaunchTaskbarTrigger,msCheckIfSiteAlreadyPinned,msCheckPinToTaskbarInSettings,msCleanUpShortcutsAfterProfileRemoval,msDefaultAppSettingsInfoBar,msDefaultBrowserPrompt,msDefaultBrowserSafeguardSupported,msDefaultBrowserTextHierarchy,msDefaultBrowserUserValueStrings,msDetectDefaultBrowserChanged,msEdge3PBaiduWebSerpLogging,msEdge3PErrorTelemetry,msEdge3PGShoppingSerpLogging,msEdge3PMainConfigDelayedFetch,msEdge3PPlaceAttributesLogging,msEdge3PReadConfigFromLocalForTest,msEdge3PSerpTestMode,msEdge3PSkipCallbackOnNavigation,msEdge3PSupplementalDomUpdate,msEdge3PTelemetry,msEdge3PTelemetryConsentOverride,msEdgeBarV3Phase1,msEdgeDefaultBrowserChangedToast,msEdgeDefaultBrowserChangedToastV2,msEdgeDefaultBrowserTrigger,msEdgeNotDefaultBrowser,msEdgeNotDefaultBrowserTrigger,msEdgeNotPinnedToTaskbarTrigger,msEdgeOmniboxPinToTaskbar,msEdgeOmniboxPinToTaskbarEligibilityTracker,msEdgeOpenShoppingHubPinned,msEdgePinnedTabContextMenuOpened,msEdgeProtectPinnedTabs,msEdgeSettingsDefaultBrowserNotDefault,msEdgeSettingsDefaultBrowserNotDefaultCannotPin,msEdgeSettingsDefaultBrowserPage,msEdgeSidePanePinnedResize,msEdgeTaskbarPinCheck,msEdgeWorkProfileShortcutManagement,msEntertainmentChinaBilibiliCheckIsEdgePinnedToTaskbar,msEntertainmentChinaCheckIsEdgePinnedToTaskbar,msEntertainmentSpotifyCheckIsEdgePinnedToTaskbar,msGamingRewardsHvaPitchCheckIsEdgePinnedToTaskbar,msImproveDefaultBrowser2ClickUxExperience,msLog3PSoftwareHijackingState,msLogIsEdgePinnedToTaskbarOnLaunch,msLogPinnedSiteStartupStatus,msLogShortcutStatusDesktop,msNotificationDefaultBrowserCampaignMLSuppression,msNurturingDefaultBrowserBannerCloseBtn,msNurturingDefaultBrowserBannerDSE,msNurturingDefaultBrowserBannerUX3GText,msNurturingDefaultBrowserMonitor,msNurturingDefaultBrowserMonitorSettings,msNurturingDefaultBrowserMonitorVariant2,msNurturingFeatureBannerDefaultBrowserChina,msNurturingGroupAppDefaultsDefaultBrowser,msNurturingGroupDefaultBrowserBanner,msNurturingPinnedSiteLaunchTriggerForIndiaGrowth,msNurturingSetEdgeAsDefaultBrowserOnMac,msNurturingTaskbarLiveEventBadgesOptOut,msNurturingTaskbarPinning,msOfferPinToTaskbarInSettings,msPerformActionPinToTaskbar,msPinnedSiteAction,msPinnedSitesForceUseShortcuts,msSegmentationPlatformCanShowPinningExperienceSkipPinnedSitesOverrideForTesting,msSegmentationPlatformIsAppPinnedToSidebarOverrideForTesting,msSegmentationPlatformIsAppPinnedToTaskbarOverrideForTesting,msSegmentationPlatformNotificationDefaultBrowserCampaign,msShortcutsProviderContinuousImportSearchHistory,msShortcutsProviderEdgeSearchHistory,msShortcutsProviderSearchRelevanceTuning,msShortcutsProviderSearchRelevanceTuningV2,msTaskbarLiveEventBadgesSettings,msTaskbarPinCoachmark,msWebUIDefaultBrowserBtr,msWhatsNewPageReminderCheckIsEdgePinnedToTaskbar";
        await Task.WhenAll(new (string Name, string Features, string? Public)[]
        {
            ("the desktop", ",msLogShortcutStatusDesktop", null), ("pinned", ",msLogIsEdgePinnedToTaskbarOnLaunch,msEdgeTaskbarPinCheck,msLogPinnedSiteStartupStatus,msCheckIfSiteAlreadyPinned", null),
            ("the default browser", ",msNurturingDefaultBrowserMonitor,msDetectDefaultBrowserChanged,msEdgeNotDefaultBrowser,msDefaultBrowserPrompt,msDefaultBrowserSafeguardSupported", null),
            ("all of them", All + Hijack, null), ("as a test", " --enable-automation --test-type", null), ("what it says", " --vmodule=*microsoft*=2,*edge*=2", null),
        }.Select(async one =>
        {
            ChromiumBrowser.Trying.Value = (one.Features, one.Public);
            var (session, browser) = await PageTests.OpenAsync("edge", SandboxInternet.Blocked);
            await using var _ = session;
            var hub = await BrowserHub.ForAsync(browser);
            await using var conversation = await hub.OpenConversationAsync();
            var tab = await conversation.OpenTabAsync(PageTests.Address("<title>.</title><p>x</p>"));
            var clock = Stopwatch.StartNew();
            try
            {
                for (; clock.Elapsed < TimeSpan.FromSeconds(100); await Task.Delay(2000)) await ActTests.ValueAsync(hub, conversation, tab, "1");
                output.WriteLine($"TRIED {one.Name}: lives");
            }
            catch (BrowserException e) { output.WriteLine($"TRIED {one.Name}: ended after {clock.Elapsed.TotalSeconds:0} s: {e.Message}"); }
        }));
    }
}

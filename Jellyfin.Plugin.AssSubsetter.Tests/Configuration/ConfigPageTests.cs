using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Configuration;

public class ConfigPageTests
{
    private static readonly string[] _relationshipExplanationFields =
    [
        "differingCodePoints",
        "differenceTypes",
        "leftCanReplaceRight",
        "rightCanReplaceLeft",
        "collectionFaceImpact",
        "retentionScore",
        "scoreComponents",
        "retainedRationale",
        "renderReportEvidence",
        "relationshipLabels",
        "actionLabels",
    ];

    [Fact]
    public void ConfigPage_ShouldTranslateEveryRetentionReasonCodeInBothLanguages()
    {
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");
        var tables = Regex.Matches(script, @"retentionReasons:\s*\{(?<entries>.*?)\n\s*\}", RegexOptions.Singleline);

        Assert.Equal(2, tables.Count);
        Assert.All(tables, table =>
        {
            string[] keys = [.. Regex.Matches(table.Groups["entries"].Value, @"(?m)^\s*(?<key>[A-Za-z]+):").Select(match => match.Groups["key"].Value)];
            Assert.Equal(RetentionReason.Codes.Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
        });
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldReferenceRegisteredExternalScript()
    {
        var html = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.html");
        Assert.Contains("data-controller=\"__plugin/ass-subsetter-config.js\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.NotNull(typeof(PluginConfiguration).Assembly.GetManifestResourceStream("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js"));
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldBindEachPageElementThroughItsOwnController()
    {
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");

        // jellyfin-web 12 calls the module's default export once for every page element it creates.
        Assert.Single(Regex.Matches(script, @"\bexport default function AssSubsetterConfigController\(view\)"));

        // Only the fallback for hosts that never call the export looks the page up in the whole document; everything
        // else is found inside the element the controller was given, so a reloaded page never binds a stale copy.
        Assert.Single(Regex.Matches(script, @"\bdocument\.querySelector(All)?\("));
        Assert.Contains("initializeConfigPage(document.querySelector('#AssSubsetterConfigPage'));", script, StringComparison.Ordinal);
        foreach (var lifecycleEvent in new[] { "viewshow", "pageshow", "viewhide", "pagehide", "viewdestroy" })
        {
            Assert.Contains($"view.addEventListener('{lifecycleEvent}'", script, StringComparison.Ordinal);
        }

        // jellyfin-apiclient rejects a failed getJSON with the Response, which has no message to show.
        Assert.DoesNotContain("ApiClient.getJSON(", script, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldContainGenerateMksOptionAndLocalizedLabels()
    {
        var html = GetConfigPageAssets();

        Assert.Contains("<option value=\"2\" data-i18n=\"optGenerateMks\">Generate MKS (Experimental)</option>", html, StringComparison.Ordinal);
        Assert.Contains("生成 MKS（实验性）", html, StringComparison.Ordinal);
        Assert.Contains("Generate MKS (Experimental)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldRecognizeEverySerializedSubtitleMode()
    {
        var html = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.html");
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");
        var select = Regex.Match(html, @"<select\b[^>]*\bid=""SubtitleMode""[^>]*>(?<options>.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, "The page must offer a subtitle mode selector.");
        var start = script.IndexOf("config.SubtitleMode;", StringComparison.Ordinal);
        var end = script.IndexOf("('#SubtitleMode').value =", start + 1, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The saved subtitle mode is not normalized before it is shown.");
        var normalization = script[start..end];

        foreach (var mode in Enum.GetValues<SubtitleProcessingMode>())
        {
            // The saved mode may arrive by name or by number; both must select the option carrying the number.
            var number = ((int)mode).ToString(CultureInfo.InvariantCulture);
            Assert.Contains($"<option value=\"{number}\"", select.Groups["options"].Value, StringComparison.Ordinal);
            Assert.Matches($@"'{mode}'\s*\|\|\s*modeVal\s*===\s*{number}\s*\)\s*modeVal\s*=\s*'{number}'", normalization);
        }
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldShowSettingsAndFontManagementAsTwoMainTabs()
    {
        var html = GetConfigPageAssets();

        Assert.Contains("id=\"GeneralSettingsTab\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"FontManagementTab\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"GeneralSettingsPanel\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"FontManagementPanel\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"CustomFontDirectories\"", html, StringComparison.Ordinal);
        Assert.Contains("data-font-view=\"analysis\"", html, StringComparison.Ordinal);
        Assert.Contains("字体管理", html, StringComparison.Ordinal);
        Assert.DoesNotContain("FontCacheFilePath", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldUseReadableRaisedButtonsForFontManagementNavigation()
    {
        var html = GetConfigPageAssets();
        string[] buttonIds =
        [
            "ReportPreviousPage", "ReportNextPage",
            "QuarantinePreviousPage", "QuarantineNextPage", "RefreshQuarantineButton",
            "RenameItemsPreviousPage", "RenameItemsNextPage",
            "NormalizeSelectedButton", "RollbackSelectedButton"
        ];

        foreach (var buttonId in buttonIds)
        {
            var button = Regex.Match(html, $@"<button\b[^>]*\bid=""{buttonId}""[^>]*>");
            Assert.True(button.Success, $"Button '{buttonId}' was not found.");
            Assert.Contains("type=\"button\"", button.Value, StringComparison.Ordinal);
            Assert.Contains("is=\"emby-button\"", button.Value, StringComparison.Ordinal);
            Assert.Matches(@"\bclass=""[^""]*\braised\b", button.Value);
        }
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldPreserveAllGeneralSettingsLoadAndSaveBindings()
    {
        var html = GetConfigPageAssets();
        string[] settingNames =
        [
            "SubtitleMode",
            "CustomFontDirectories",
            "ProtectedFontDirectories",
            "PreferredFontDirectories",
            "MaxCacheSizeMB",
            "FontHistoryRetentionCount",
            "FontInventoryScanConcurrency",
            "FontDeepAnalysisConcurrency",
            "EnableScheduledFontAnalysis",
            "EnableScheduledFontQuarantine",
            "EnableScheduledFontRenaming",
            "EnableAutoScanProcessing",
            "EnablePrefetchSubsetting",
            "PrefetchTriggerPercent",
            "FallbackToOriginalOnError",
            "AssToSupFrameRate",
            "WaitForSupConversion"
        ];

        foreach (var settingName in settingNames)
        {
            Assert.Contains($"id=\"{settingName}\"", html, StringComparison.Ordinal);
            Assert.Contains($"config.{settingName}", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EmbeddedConfigPage_DefaultsShouldMatchPluginConfigurationAndBeUsedOnLoadAndSave()
    {
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");
        var block = Regex.Match(script, @"defaults:\s*\{(?<body>[^}]*)\}");
        Assert.True(block.Success, "configPage.js must declare AssSubsetterConfig.defaults.");
        var entries = Regex.Matches(block.Groups["body"].Value, @"(?<name>\w+):\s*(?<value>\d+)");
        Assert.NotEmpty(entries);
        var configuration = new PluginConfiguration();

        foreach (Match entry in entries)
        {
            var name = entry.Groups["name"].Value;
            var property = typeof(PluginConfiguration).GetProperty(name);
            Assert.NotNull(property);
            Assert.Equal(Convert.ToString(property.GetValue(configuration), CultureInfo.InvariantCulture), entry.Groups["value"].Value);
            Assert.Equal(2, Regex.Matches(script, $@"AssSubsetterConfig\.defaults\.{name}\b").Count);
        }
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldDefaultToNoSelectedQuarantineItems()
    {
        var html = GetConfigPageAssets();

        Assert.Matches(@"\bselectedFileIds\s*:\s*new Set\(\s*\)", html);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldUseBoundedServerPagingAndPollPersistedOperations()
    {
        var html = GetConfigPageAssets();

        Assert.Contains("pageSize: 50", html, StringComparison.Ordinal);
        Assert.Contains("var maximumFontPageSize = " + FontPageLimits.MaximumPageSize.ToString(CultureInfo.InvariantCulture) + ";", html, StringComparison.Ordinal);
        Assert.Contains("operations/" , html, StringComparison.Ordinal);
        Assert.Contains("pollOperation", html, StringComparison.Ordinal);
        Assert.Contains("operationStatus", html, StringComparison.Ordinal);
        Assert.Contains("authenticatedFetch('export'", html, StringComparison.Ordinal);
        Assert.Contains("{ analysisBatchId: batchId }", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldWireEveryFontMaintenanceActionToTheTaskApi()
    {
        var html = GetConfigPageAssets();
        string[] operationRoutes =
        [
            "operations/analyze",
            "operations/quarantine",
            "operations/quarantine/all-verified",
            "operations/restore",
            "operations/purge",
            "operations/normalize-names",
            "operations/rename-rollback",
            "operations/rebuild-derived-data"
        ];

        foreach (var operationRoute in operationRoutes)
        {
            Assert.Contains(operationRoute, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldExposeOverviewDiagnosticsAndEveryAnalysisReportFilter()
    {
        var html = GetConfigPageAssets();

        string[] overviewBindings =
        [
            "publishedGenerationId",
            "eligibleQuarantineCount",
            "reclaimableBytes",
            "databaseHealth",
            "phaseTimings",
            "FontDatabaseSummary",
            "FontDatabaseValues",
            "FontPerformanceRows"
        ];
        string[] reportFilters =
        [
            "ReportRelationshipFilter",
            "ReportUnclassifiableFilter",
            "ReportDirectoryFilter",
            "ReportTechnologyFilter",
            "ReportActionFilter",
            "analysis-report-rows"
        ];

        Assert.All(overviewBindings, binding => Assert.Contains(binding, html, StringComparison.Ordinal));
        Assert.DoesNotContain("id=\"FontDatabaseTab\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-font-view=\"database\"", html, StringComparison.Ordinal);
        Assert.All(reportFilters, filter => Assert.Contains(filter, html, StringComparison.Ordinal));
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldBindAllVerifiedConfirmationBodyToItsRoute()
    {
        var html = GetConfigPageAssets();
        var call = GetOperationCall(html, "operations/quarantine/all-verified");

        Assert.Contains("batchId: batchId", call, StringComparison.Ordinal);
        Assert.Contains("confirmAllVerified: true", call, StringComparison.Ordinal);
        AssertKeyedByRequest(html, call);
    }

    [Theory]
    [InlineData("operations/restore")]
    [InlineData("operations/normalize-names")]
    [InlineData("operations/rename-rollback")]
    public void EmbeddedConfigPage_ShouldBindMaintenanceSelectionBodyToItsRoute(string route)
    {
        var html = GetConfigPageAssets();
        var call = GetOperationCall(html, route);

        if (route == "operations/normalize-names")
        {
            Assert.Contains("generationId: context.generationId", call, StringComparison.Ordinal);
            Assert.Contains("analysisBatchId: context.analysisBatchId", call, StringComparison.Ordinal);
            Assert.Contains("ruleFingerprint: context.ruleFingerprint", call, StringComparison.Ordinal);
            Assert.Contains("selectedFileIds: selected", call, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("batchId: batchId", call, StringComparison.Ordinal);
            Assert.Contains("selectedFileIds: byBatch.get(batchId)", call, StringComparison.Ordinal);
        }
        AssertKeyedByRequest(html, call);
    }

    // Every queued request gets its idempotency key from queueOperation, which keeps one key per request body until the
    // server accepts it, so a retry of the same selection is recorded once.
    private static void AssertKeyedByRequest(string html, string call)
    {
        Assert.DoesNotContain("idempotencyKey", call, StringComparison.Ordinal);
        Assert.Contains("idempotencyKey: operationKey(path, body)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldConfirmAllVerifiedCandidatesWithBatchCountAndBytes()
    {
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");
        string[] placeholders = ["batchId", "itemCount", "bytes"];

        // The final confirmation in each language shows the batch, the number of files and their size.
        var confirmations = Regex.Matches(script, @"\bconfirmAllVerified:\s*'(?<text>[^']*)'");
        Assert.Equal(2, confirmations.Count);
        Assert.All(confirmations, confirmation => Assert.All(placeholders,
            name => Assert.Contains("{" + name + "}", confirmation.Groups["text"].Value, StringComparison.Ordinal)));

        // The confirming function fills those placeholders from the overview the server reports for that batch.
        var start = script.IndexOf("function confirmAllVerified()", StringComparison.Ordinal);
        Assert.True(start >= 0, "The all-verified confirmation was not found.");
        var end = script.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        var body = script[start..(end < 0 ? script.Length : end)];
        var values = Regex.Match(body, @"formatNamedText\(strings\.confirmAllVerified,\s*\{(?<values>[^}]*)\}");
        Assert.True(values.Success, "The confirmation text is not formatted with its values.");
        Assert.All(placeholders, name => Assert.Matches($@"\b{name}\s*:", values.Groups["values"].Value));
        Assert.Contains("overview.eligibleQuarantineCount", body, StringComparison.Ordinal);
        Assert.Contains("overview.reclaimableBytes", body, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldRenderDynamicValuesWithoutHtmlInterpolation()
    {
        var html = GetConfigPageAssets();

        Assert.DoesNotContain("innerHTML", html, StringComparison.Ordinal);
        Assert.Contains("textContent", html, StringComparison.Ordinal);
        Assert.Contains("createTextCell", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldDistinguishUnavailableProofFromAbsentOptionalFeatures()
    {
        var html = GetConfigPageAssets();

        Assert.Contains("['Unknown', 'Passed', 'Failed', 'NotApplicable']", html, StringComparison.Ordinal);
        Assert.Contains("无法验证", html, StringComparison.Ordinal);
        Assert.Contains("不适用", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldRenderCompleteRelationshipExplanation()
    {
        var html = GetConfigPageAssets();

        Assert.All(_relationshipExplanationFields,
            value => Assert.Contains(value, html, StringComparison.Ordinal));
        Assert.Contains("'fontPathGrid'", html, StringComparison.Ordinal);
        Assert.Contains("'fontScoreGrid'", html, StringComparison.Ordinal);
        Assert.Contains("#ReportRelationshipFilter option", html, StringComparison.Ordinal);
        Assert.Contains("#ReportActionFilter option", html, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldRenderDuplicateGroupAsFileCardsAndExpandablePairProof()
    {
        var page = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.html");
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");

        // Group members render as styled file cards and an expandable list of pair proofs.
        string[] classNames = ["fontGroupFileGrid", "fontGroupPairList"];
        foreach (var className in classNames)
        {
            Assert.Contains("." + className, page, StringComparison.Ordinal);
            Assert.Contains("'" + className + "'", script, StringComparison.Ordinal);
        }

        Assert.Contains("localizeRetentionReason(", script, StringComparison.Ordinal);
        Assert.Contains("id=\"ReportSelectionStatus\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedConfigPage_ShouldUseSourceSelectionsAndServerStatusPaging()
    {
        var html = GetConfigPageAssets();

        Assert.Contains("id=\"RenameItemsPreviousPage\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"RenameItemsNextPage\"", html, StringComparison.Ordinal);
        Assert.Contains("authenticatedFetch('rename/items'", html, StringComparison.Ordinal);
        Assert.Contains(".fontRenameCard--selected", html, StringComparison.Ordinal);
        Assert.Contains("id=\"RenameStatus-pending\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"RenameStatus-skipped\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"RenameStatus-failed\"", html, StringComparison.Ordinal);
        Assert.Contains("fontManagementState.renameFileIds.clear();", html, StringComparison.Ordinal);
    }

    [Fact]
    public void NamingHelpUsesServerCatalogAndOnlyTextFormatting()
    {
        var script = ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");

        // The field help comes from the validation route, and the rules sent there use the version the server accepts.
        Assert.Contains("'rename/templates/validate'", script, StringComparison.Ordinal);
        Assert.Contains("fontManagementState.namingFields", script, StringComparison.Ordinal);
        var versions = Regex.Matches(script, @"\bformatVersion\s*:\s*(?<version>\d+)");
        Assert.NotEmpty(versions);
        Assert.All(versions, version => Assert.Equal(
            FontNamingRules.CurrentFormatVersion.ToString(CultureInfo.InvariantCulture), version.Groups["version"].Value));

        // Both languages explain the same naming errors, including text the server rejects as invalid Unicode.
        var tables = Regex.Matches(script, @"""namingErrors"":\s*\{(?<entries>.*?)\n\s*\}", RegexOptions.Singleline);
        Assert.Equal(2, tables.Count);
        string[][] codes = [.. tables.Select(table => Regex.Matches(table.Groups["entries"].Value, @"""(?<code>[a-z-]+)"":")
            .Select(match => match.Groups["code"].Value).Order(StringComparer.Ordinal).ToArray())];
        Assert.Equal(codes[0], codes[1]);
        Assert.Contains("invalid-unicode", codes[0]);
    }
    private static string GetConfigPageAssets()
    {
        return ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.html")
            + Environment.NewLine
            + ReadResource("Jellyfin.Plugin.AssSubsetter.Configuration.configPage.js");
    }

    private static string ReadResource(string name)
    {
        var assembly = typeof(PluginConfiguration).Assembly;
        using var stream = assembly.GetManifestResourceStream(name);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private static string GetOperationCall(string html, string route)
    {
        var marker = $"queueOperation('{route}', {{";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            // Quarantine requests go through queueQuarantine, which passes the same body on to queueOperation.
            marker = $"queueQuarantine('{route}', {{";
            start = html.IndexOf(marker, StringComparison.Ordinal);
        }

        if (start < 0 && html.Contains($"queueByBatch('{route}', ", StringComparison.Ordinal))
        {
            // Restore and rename rollback send one request per source batch, all with the body built in queueByBatch.
            marker = "queueOperation(path, {";
            start = html.IndexOf(marker, html.IndexOf("function queueByBatch(", StringComparison.Ordinal), StringComparison.Ordinal);
        }

        Assert.True(start >= 0, $"Operation call for route '{route}' was not found.");
        var bodyEnd = html.IndexOf('}', start + marker.Length);
        Assert.True(bodyEnd > start, $"Operation body for route '{route}' was not closed.");
        return html[start..(bodyEnd + 1)];
    }
    [Fact]
    public void RenamePageUsesCurrentStatusPagingAndShowsStaleReasons()
    {
        var assets = GetConfigPageAssets();
        Assert.Contains("rename/items", assets, StringComparison.Ordinal);
        Assert.Contains("operations/normalize-names", assets, StringComparison.Ordinal);
        Assert.Contains("staleReasons", assets, StringComparison.Ordinal);
    }

}

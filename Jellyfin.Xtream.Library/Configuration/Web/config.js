// config.js is loaded twice in the same JS realm when the Jellyfin dashboard AJAX-replaces
// the plugin config page (revisit + back, or remove-provider then return). The previous shape
// was a top-level `const XtreamLibraryConfig = { ... }`; re-declaring a top-level `const` in the
// same realm throws SyntaxError before any code below runs, which detaches every event handler
// that initXtreamLibraryConfig() binds at the bottom of this file. Two layers of fix:
//
//   1. The outer binding is `var`, not `const`. `var` redeclaration in classic script scope is
//      a no-op, so the second eval parses silently. (GitHub #101.)
//   2. The object literal lives inside an IIFE that returns a cached `globalThis.XtreamLibraryConfig`
//      on re-entry, so the literal is built once and reused.
//
// Both layers are needed: the IIFE alone does not prevent the outer `const` SyntaxError because
// the parser sees the declaration before it runs the body.
var XtreamLibraryConfig = (function () {
    if (typeof globalThis !== 'undefined' && globalThis.XtreamLibraryConfig) {
        return globalThis.XtreamLibraryConfig;
    }
    const obj = {
    pluginUniqueId: '63ba5fcd-c8ce-421a-83e8-ba0b11030d53',

    // Multi-provider state
    providers: [],
    activeProviderIndex: 0,

    // Cache for loaded categories
    vodCategories: [],
    seriesCategories: [],
    liveCategories: [],
    selectedVodCategoryIds: [],
    selectedSeriesCategoryIds: [],
    selectedLiveCategoryIds: [],

    // Per-channel Live TV exclusions (stream IDs that are unchecked under their category)
    excludedLiveStreamIds: [],
    // Session cache of channels per category (not persisted)
    liveChannelsByCategory: {},
    // Track which Live TV categories are currently expanded in the UI
    expandedLiveCategories: {},

    // Per-item VOD/Series exclusions (item IDs unchecked under their category) — per active provider
    excludedVodStreamIds: [],
    excludedSeriesIds: [],
    // Session cache of items per category, keyed by type then category id (not persisted)
    contentItemsByCategory: { vod: {}, series: {} },
    // Track which VOD/Series categories are currently expanded in the UI, keyed by type
    expandedContentCategories: { vod: {}, series: {} },

    // Folder definitions for multi-folder mode
    // Each entry: { name: 'FolderName', categoryIds: [1, 2, 3] }
    vodFolderDefinitions: [],
    seriesFolderDefinitions: [],

    // Track last clicked checkbox per category type for shift+click range selection
    lastClickedIndex: { vod: null, series: null, live: null },

    // Dashboard polling
    dashboardProgressInterval: null,

    // Creates a new provider config object with sensible defaults
    makeDefaultProvider: function (index) {
        return {
            Name: 'Provider ' + (index + 1),
            IsEnabled: true,
            BaseUrl: '',
            Username: '',
            Password: '',
            UserAgent: '',
            LibraryPath: index === 0 ? '/config/xtream-library' : '/config/xtream-library-' + (index + 1),
            SyncMovies: true,
            SyncSeries: true,
            SelectedVodCategoryIds: [],
            SelectedSeriesCategoryIds: [],
            ExcludedVodStreamIds: [],
            ExcludedSeriesIds: [],
            MovieFolderMode: 'Single',
            SeriesFolderMode: 'Single',
            MovieCategoriesMode: 'Include',
            SeriesCategoriesMode: 'Include',
            MovieFolderMappings: '',
            SeriesFolderMappings: '',
            TmdbFolderIdOverrides: '',
            TvdbFolderIdOverrides: '',
            CustomTitleRemoveTerms: '',
            RegexRemovalPatterns: '',
            VersionLanguageRules: '',
            VersionLanguageDefault: '',
            OneStreamPerVersionLabel: false,
            DownloadArtworkForUnmatched: true,
            FallbackToYearlessLookup: false,
            EnableProactiveMediaInfo: false,
            EnableDispatcharrMode: false,
            DispatcharrApiUser: '',
            DispatcharrApiPass: '',
            EnableIncrementalSync: true,
            FullSyncIntervalDays: 7,
            CleanupOrphans: true,
            OrphanSafetyThreshold: 0.2,
            SmartSkipExisting: true,
            SyncParallelism: 10,
            CategoryBatchSize: 25,
            RequestDelayMs: 50,
            MaxRetries: 3,
            RetryDelayMs: 1000,
            TimeoutSeconds: 300,
        };
    },

    // Renders the provider selector <select> element
    renderProviderSelector: function () {
        var sel = document.getElementById('selActiveProvider');
        if (!sel) return;
        sel.innerHTML = '';
        for (var i = 0; i < this.providers.length; i++) {
            var opt = document.createElement('option');
            opt.value = i;
            var label = this.providers[i].Name || ('Provider ' + (i + 1));
            if (!this.providers[i].IsEnabled) label += ' (disabled)';
            opt.textContent = label;
            sel.appendChild(opt);
        }
        sel.value = this.activeProviderIndex;
    },

    // Populates all per-provider UI fields from providers[index]
    /** The question asked before the active provider is removed. */
    removeProviderPrompt: function () {
        var idx = this.activeProviderIndex;
        var name = this.providers[idx].Name || ('Provider ' + (idx + 1));
        var text = 'Remove "' + name + '"? This cannot be undone.';
        if (this.providers.length <= 1) {
            // GitHub #184: the only provider can be removed too, to start over with another one.
            text += '\n\nIt is replaced by an empty provider using the same library path. Fill in the new provider and click Save to keep the change. '
                + 'The movie and series files already there are not removed now. Use Delete Movies/Series Library for a clean start: the next sync only removes old files as orphans while they stay under the Orphan Safety Threshold, and a library of ten files or fewer has no such limit. '
                + 'Live TV channel selection and Channel Overrides are kept; they refer to channel ids, so with another provider they usually need to be set again.';
        }

        return text;
    },

    /**
     * Removes the active provider. The last one is replaced by an empty provider, since the page
     * needs one to show, and it keeps the library path the Jellyfin libraries already point at.
     */
    removeActiveProvider: function () {
        var idx = this.activeProviderIndex;
        var removed = this.providers.splice(idx, 1)[0];
        if (this.providers.length === 0) {
            var fresh = this.makeDefaultProvider(0);
            if (removed && removed.LibraryPath) {
                fresh.LibraryPath = removed.LibraryPath;
            }

            this.providers.push(fresh);
        }

        this.renderProviderSelector();
        this.loadProviderIntoUI(0);
    },

    loadProviderIntoUI: function (index) {
        var self = this;
        var p = this.providers[index];
        if (!p) return;
        this.activeProviderIndex = index;

        document.getElementById('txtName').value = p.Name || '';
        document.getElementById('txtBaseUrl').value = p.BaseUrl || '';
        document.getElementById('txtUsername').value = p.Username || '';
        document.getElementById('txtPassword').value = p.Password || '';
        document.getElementById('txtUserAgent').value = p.UserAgent || '';
        document.getElementById('txtLibraryPath').value = p.LibraryPath || '/config/xtream-library';
        document.getElementById('chkSyncMovies').checked = p.SyncMovies !== false;
        document.getElementById('chkSyncSeries').checked = p.SyncSeries !== false;
        document.getElementById('chkCleanupOrphans').checked = p.CleanupOrphans !== false;
        document.getElementById('txtOrphanSafetyThreshold').value = Math.round((p.OrphanSafetyThreshold != null ? p.OrphanSafetyThreshold : 0.20) * 100);
        self.updateOrphanSafetyThresholdVisibility();

        self.selectedVodCategoryIds = p.SelectedVodCategoryIds || [];
        self.selectedSeriesCategoryIds = p.SelectedSeriesCategoryIds || [];
        self.excludedVodStreamIds = p.ExcludedVodStreamIds || [];
        self.excludedSeriesIds = p.ExcludedSeriesIds || [];
        self.contentItemsByCategory = { vod: {}, series: {} };
        self.expandedContentCategories = { vod: {}, series: {} };
        // The category lists belong to the provider that was shown. Drop them, and make a request
        // still running for that provider land nowhere, so its categories cannot end up in this
        // provider's selection (CodeRabbit on #189).
        self.vodCategories = [];
        self.seriesCategories = [];
        self.categoryLoadGeneration = (self.categoryLoadGeneration || 0) + 1;

        document.getElementById('txtTmdbFolderIdOverrides').value = p.TmdbFolderIdOverrides || '';
        document.getElementById('txtTvdbFolderIdOverrides').value = p.TvdbFolderIdOverrides || '';

        document.getElementById('selMovieFolderMode').value = p.MovieFolderMode || 'Single';
        document.getElementById('selSeriesFolderMode').value = p.SeriesFolderMode || 'Single';

        document.getElementById('selMovieCategoriesMode').value = p.MovieCategoriesMode || 'Include';
        document.getElementById('selSeriesCategoriesMode').value = p.SeriesCategoriesMode || 'Include';

        self.vodFolderDefinitions = self.parseFolderMappings(p.MovieFolderMappings);
        self.seriesFolderDefinitions = self.parseFolderMappings(p.SeriesFolderMappings);

        document.getElementById('chkFallbackToYearlessLookup').checked = p.FallbackToYearlessLookup === true;

        var txtCustomTerms = document.getElementById('txtCustomTitleRemoveTerms');
        if (txtCustomTerms) txtCustomTerms.value = p.CustomTitleRemoveTerms || '';
        var txtRegexPatterns = document.getElementById('txtRegexRemovalPatterns');
        if (txtRegexPatterns) txtRegexPatterns.value = p.RegexRemovalPatterns || '';

        document.getElementById('txtSyncParallelism').value = p.SyncParallelism || 10;
        document.getElementById('txtCategoryBatchSize').value = p.CategoryBatchSize || 25;
        // ?? rather than ||: 0 is a real setting (no gap), and || turned it back into 50 (#122).
        document.getElementById('txtRequestDelayMs').value = p.RequestDelayMs ?? 50;
        document.getElementById('txtMaxRetries').value = p.MaxRetries || 3;
        document.getElementById('txtRetryDelayMs').value = p.RetryDelayMs || 1000;
        document.getElementById('txtTimeoutSeconds').value = p.TimeoutSeconds || 300;

        document.getElementById('chkDownloadArtworkForUnmatched').checked = p.DownloadArtworkForUnmatched !== false;
        document.getElementById('chkEnableIncrementalSync').checked = p.EnableIncrementalSync !== false;
        document.getElementById('txtFullSyncIntervalDays').value = p.FullSyncIntervalDays || 7;
        document.getElementById('chkEnableProactiveMediaInfo').checked = p.EnableProactiveMediaInfo || false;

        document.getElementById('chkEnableDispatcharrMode').checked = p.EnableDispatcharrMode || false;
        document.getElementById('txtDispatcharrBaseUrl').value = p.DispatcharrBaseUrl || '';
        document.getElementById('chkGroupMoviesByTmdbId').checked = p.GroupMoviesByTmdbId === true;
        document.getElementById('txtVersionLanguageRules').value = p.VersionLanguageRules || '';
        document.getElementById('txtVersionLanguageDefault').value = p.VersionLanguageDefault || '';
        document.getElementById('chkOneStreamPerVersionLabel').checked = p.OneStreamPerVersionLabel === true;
        self.updateVersionLanguageVisibility();
        document.getElementById('txtDispatcharrApiUser').value = p.DispatcharrApiUser || '';
        document.getElementById('txtDispatcharrApiPass').value = p.DispatcharrApiPass || '';
        self.updateDispatcharrVisibility();

        self.updateFolderModeVisibility('vod');
        self.updateFolderModeVisibility('series');

        // Clear category lists - they'll be reloaded when user clicks Load
        document.getElementById('vodCategoryList').innerHTML = '';
        document.getElementById('seriesCategoryList').innerHTML = '';
        var vodStatus = document.getElementById('vodCategoryLoadStatus');
        if (vodStatus) vodStatus.innerHTML = '';
        var seriesStatus = document.getElementById('seriesCategoryLoadStatus');
        if (seriesStatus) seriesStatus.innerHTML = '';

        // Auto-load categories if credentials are configured
        if (p.BaseUrl && p.Username) {
            self.loadVodCategories();
            self.loadSeriesCategories();
        }
    },

    // Writes all per-provider UI fields back to providers[activeProviderIndex]
    updateActiveProviderFromUI: function () {
        var p = this.providers[this.activeProviderIndex];
        if (!p) return;

        p.Name = document.getElementById('txtName').value.trim();
        p.BaseUrl = document.getElementById('txtBaseUrl').value.trim().replace(/\/$/, '');
        p.Username = document.getElementById('txtUsername').value.trim();
        p.Password = document.getElementById('txtPassword').value.trim();
        p.UserAgent = document.getElementById('txtUserAgent').value.trim();
        p.LibraryPath = document.getElementById('txtLibraryPath').value.trim();
        p.SyncMovies = document.getElementById('chkSyncMovies').checked;
        p.SyncSeries = document.getElementById('chkSyncSeries').checked;
        p.CleanupOrphans = document.getElementById('chkCleanupOrphans').checked;
        var orphanSafetyThresholdValue = parseInt(document.getElementById('txtOrphanSafetyThreshold').value);
        p.OrphanSafetyThreshold = (isNaN(orphanSafetyThresholdValue) ? 20 : orphanSafetyThresholdValue) / 100;

        p.MovieCategoriesMode = document.getElementById('selMovieCategoriesMode').value;
        p.SeriesCategoriesMode = document.getElementById('selSeriesCategoriesMode').value;

        var movieMode = document.getElementById('selMovieFolderMode').value;
        var seriesMode = document.getElementById('selSeriesFolderMode').value;
        p.MovieFolderMode = movieMode;
        p.SeriesFolderMode = seriesMode;

        if (movieMode === 'Single') {
            p.SelectedVodCategoryIds = this.getContentCategoryIdsForSave('vod');
            p.MovieFolderMappings = '';
        } else {
            // Multiple folder mode. SelectedVodCategoryIds is the only thing the sync consults to
            // decide *whether* a category is synced (StrmSyncService.SyncMoviesAsync); the folder
            // mappings only decide *where* the files land. It therefore has to carry the union of
            // the categories assigned to folders - reading the flat checkbox list here yields an
            // empty array (that list is hidden, and often never rendered, in this mode), and an
            // empty array means "sync every category on the provider".
            this.updateFolderDefinitionsFromUI('vod');
            p.MovieCategoriesMode = 'Include';
            p.SelectedVodCategoryIds = this.getAllCategoryIdsFromFolders('vod');
            p.MovieFolderMappings = this.buildFolderMappings(this.vodFolderDefinitions);
        }

        if (seriesMode === 'Single') {
            p.SelectedSeriesCategoryIds = this.getContentCategoryIdsForSave('series');
            p.SeriesFolderMappings = '';
        } else {
            // Same as movies above: the union of the folder-assigned categories, not the hidden
            // flat checkbox list.
            this.updateFolderDefinitionsFromUI('series');
            p.SeriesCategoriesMode = 'Include';
            p.SelectedSeriesCategoryIds = this.getAllCategoryIdsFromFolders('series');
            p.SeriesFolderMappings = this.buildFolderMappings(this.seriesFolderDefinitions);
        }

        // Persist per-item exclusions regardless of folder mode (empty = sync everything).
        p.ExcludedVodStreamIds = this.excludedVodStreamIds.slice();
        p.ExcludedSeriesIds = this.excludedSeriesIds.slice();

        p.TmdbFolderIdOverrides = document.getElementById('txtTmdbFolderIdOverrides').value;
        p.TvdbFolderIdOverrides = document.getElementById('txtTvdbFolderIdOverrides').value;

        p.FallbackToYearlessLookup = document.getElementById('chkFallbackToYearlessLookup').checked;

        var txtCustomTermsSave = document.getElementById('txtCustomTitleRemoveTerms');
        if (txtCustomTermsSave) p.CustomTitleRemoveTerms = txtCustomTermsSave.value;
        var txtRegexPatternsSave = document.getElementById('txtRegexRemovalPatterns');
        if (txtRegexPatternsSave) p.RegexRemovalPatterns = txtRegexPatternsSave.value;

        p.SyncParallelism = parseInt(document.getElementById('txtSyncParallelism').value) || 10;
        p.CategoryBatchSize = parseInt(document.getElementById('txtCategoryBatchSize').value) || 25;
        var requestDelay = parseInt(document.getElementById('txtRequestDelayMs').value, 10);
        p.RequestDelayMs = Number.isNaN(requestDelay) ? 50 : requestDelay;
        p.MaxRetries = parseInt(document.getElementById('txtMaxRetries').value) || 3;
        p.RetryDelayMs = parseInt(document.getElementById('txtRetryDelayMs').value) || 1000;
        p.TimeoutSeconds = parseInt(document.getElementById('txtTimeoutSeconds').value) || 300;

        p.DownloadArtworkForUnmatched = document.getElementById('chkDownloadArtworkForUnmatched').checked;
        p.EnableIncrementalSync = document.getElementById('chkEnableIncrementalSync').checked;
        p.FullSyncIntervalDays = parseInt(document.getElementById('txtFullSyncIntervalDays').value) || 7;
        p.EnableProactiveMediaInfo = document.getElementById('chkEnableProactiveMediaInfo').checked;

        p.EnableDispatcharrMode = document.getElementById('chkEnableDispatcharrMode').checked;
        p.DispatcharrBaseUrl = document.getElementById('txtDispatcharrBaseUrl').value.trim().replace(/\/$/, '');
        p.GroupMoviesByTmdbId = document.getElementById('chkGroupMoviesByTmdbId').checked;
        p.VersionLanguageRules = document.getElementById('txtVersionLanguageRules').value;
        p.VersionLanguageDefault = document.getElementById('txtVersionLanguageDefault').value.trim();
        p.OneStreamPerVersionLabel = document.getElementById('chkOneStreamPerVersionLabel').checked;
        p.DispatcharrApiUser = document.getElementById('txtDispatcharrApiUser').value.trim();
        p.DispatcharrApiPass = document.getElementById('txtDispatcharrApiPass').value.trim();
    },

    providerTabs: ['provider', 'movies', 'series'],

    // Tab switching
    switchTab: function (tabName) {
        document.querySelectorAll('.xtream-tab').forEach(function (tab) {
            const isActive = tab.getAttribute('data-tab') === tabName;
            tab.classList.toggle('active', isActive);
            tab.setAttribute('aria-selected', isActive ? 'true' : 'false');
        });
        document.querySelectorAll('.xtream-tab-content').forEach(function (content) {
            content.classList.remove('active');
        });
        var tabContent = document.getElementById('tab-' + tabName);
        if (tabContent) {
            tabContent.classList.add('active');
        }

        // Dashboard, Live TV and General are not per provider, so a provider picker there only
        // suggests they are. The bar starts hidden in the markup, since the page opens on Dashboard.
        var providerBar = document.getElementById('providerBar');
        if (providerBar) {
            providerBar.style.display = this.providerTabs.indexOf(tabName) >= 0 ? '' : 'none';
        }

        if (tabName === 'dashboard') {
            this.loadDashboard();
        }
    },

    loadConfig: function () {
        Dashboard.showLoadingMsg();
        const self = this;

        ApiClient.getPluginConfiguration(this.pluginUniqueId).then(function (config) {
            // Load providers — migration produces at least one entry on first load
            if (config.Providers && config.Providers.length > 0) {
                self.providers = config.Providers;
            } else {
                self.providers = [self.makeDefaultProvider(0)];
            }
            self.activeProviderIndex = 0;
            self.renderProviderSelector();
            self.loadProviderIntoUI(0);

            // Global settings (not per-provider)
            document.getElementById('txtSyncInterval').value = config.SyncIntervalMinutes || 60;
            document.getElementById('chkTriggerScan').checked = config.TriggerLibraryScan === true;
            document.getElementById('chkEnableMetadataLookup').checked = config.EnableMetadataLookup !== false;
            // Same rule as the server: a code it has no table for means off.
            var genreLanguage = String(config.GenreLanguage || '').trim().toLowerCase().split(/[-_]/)[0];
            document.getElementById('selGenreLanguage').value =
                ['en', 'nl'].indexOf(genreLanguage) >= 0 ? genreLanguage : '';
            document.getElementById('txtGenreMappings').value = config.GenreMappings || '';
            document.getElementById('chkOmitGenresWhenTmdbIdKnown').checked = config.OmitGenresWhenTmdbIdKnown === true;
            document.getElementById('chkEnableLibraryBadge').checked = config.EnableLibraryBadge === true;
            document.getElementById('txtLibraryBadgeText').value = config.LibraryBadgeText || 'IPTV';
            // Same rule as the server: any letter case, anything else is bottom right.
            var badgeCorner = String(config.LibraryBadgeCorner || '').toLowerCase();
            document.getElementById('selLibraryBadgeCorner').value =
                ['TopLeft', 'TopRight', 'BottomLeft', 'BottomRight'].filter(function (c) {
                    return c.toLowerCase() === badgeCorner;
                })[0] || 'BottomRight';
            document.getElementById('chkLibraryBadgeOnMovies').checked = config.LibraryBadgeOnMovies !== false;
            document.getElementById('chkLibraryBadgeOnSeries').checked = config.LibraryBadgeOnSeries !== false;
            document.getElementById('chkLibraryBadgeOnSeasons').checked = config.LibraryBadgeOnSeasons !== false;
            document.getElementById('chkLibraryBadgeOnEpisodes').checked = config.LibraryBadgeOnEpisodes !== false;
            document.getElementById('chkUseBetaChannel').checked = config.UseBetaChannel === true;
            document.getElementById('txtMetadataParallelism').value = config.MetadataParallelism || 3;

            // Schedule settings
            document.getElementById('selSyncScheduleType').value = config.SyncScheduleType || 'Interval';
            // ?? rather than ||: hour 0 is midnight, and || moved it to 03:00 on every save.
            document.getElementById('selSyncDailyHour').value = config.SyncDailyHour ?? 3;
            document.getElementById('selSyncDailyMinute').value = config.SyncDailyMinute || 0;
            self.updateScheduleVisibility();

            // Live TV settings
            document.getElementById('chkEnableLiveTv').checked = config.EnableLiveTv || false;
            document.getElementById('chkEnableNativeTuner').checked = config.EnableNativeTuner || false;
            document.getElementById('chkEnableEpg').checked = config.EnableEpg !== false;
            document.getElementById('chkPreferPortraitProgramImages').checked = config.PreferPortraitProgramImages !== false;
            document.getElementById('chkIncludeProgramImages').checked = config.IncludeProgramImages !== false;
            document.getElementById('selLiveTvOutputFormat').value = config.LiveTvOutputFormat || 'ts';
            document.getElementById('chkIncludeAdultChannels').checked = config.IncludeAdultChannels || false;
            document.getElementById('txtM3UCacheMinutes').value = config.M3UCacheMinutes || 15;
            document.getElementById('txtEpgCacheMinutes').value = config.EpgCacheMinutes || 30;
            document.getElementById('txtEpgKeepLastHours').value = config.EpgKeepLastHours ?? 24;
            document.getElementById('txtLiveTvLoadWaitSeconds').value = config.LiveTvLoadWaitSeconds ?? 30;
            document.getElementById('txtLiveTvFailureCooldownSeconds').value = config.LiveTvFailureCooldownSeconds ?? 60;
            document.getElementById('txtEpgDaysToFetch').value = config.EpgDaysToFetch || 2;
            document.getElementById('txtEpgParallelism').value = config.EpgParallelism || 5;
            self.selectedLiveCategoryIds = config.SelectedLiveCategoryIds || [];
            self.excludedLiveStreamIds = config.ExcludedLiveStreamIds || [];

            // Live channel selection mode (IncludeAll | Custom | ExcludeSelected). Backend defaults to
            // IncludeAll on fresh installs; existing configs with state are migrated to Custom on startup.
            var liveMode = config.LiveChannelMode || 'IncludeAll';
            var modeRadios = document.getElementsByName('LiveChannelMode');
            for (var i = 0; i < modeRadios.length; i++) {
                modeRadios[i].checked = (modeRadios[i].value === liveMode);
            }
            self.updateLiveChannelModeVisibility();

            // Title cleaning
            document.getElementById('chkEnableChannelNameCleaning').checked = config.EnableChannelNameCleaning !== false;
            document.getElementById('chkLiveTvNumberByCategory').checked = config.LiveTvNumberByCategory === true;
            document.getElementById('chkLiveTvCategoryAsTag').checked = config.LiveTvCategoryAsTag === true;
            document.getElementById('chkLiveTvTreatAsLocal').checked = config.LiveTvTreatAsLocal === true;
            document.getElementById('txtChannelRemoveTerms').value = config.ChannelRemoveTerms || '';

            // Channel overrides
            document.getElementById('txtChannelOverrides').value = config.ChannelOverrides || '';

            // Catch-up
            document.getElementById('txtLiveTvEndpointAllowedIps').value = config.LiveTvEndpointAllowedIps || '';
            document.getElementById('chkPublishLiveTvPlaylists').checked = config.PublishLiveTvPlaylists || false;
            document.getElementById('chkEnableCatchup').checked = config.EnableCatchup || false;
            document.getElementById('txtCatchupDays').value = config.CatchupDays || 7;
            document.getElementById('chkEmitCredentialedCatchupSource').checked = config.EmitCredentialedCatchupSource || false;
            document.getElementById('chkShowCatchupInJellyfin').checked = config.ShowCatchupInJellyfin || false;
            document.getElementById('txtCatchupBlockMinutes').value =
                config.CatchupBlockMinutes != null ? config.CatchupBlockMinutes : 30;
            // Zero is the intended value here, so || would quietly rewrite it to itself and, more
            // to the point, would swallow a saved negative correction.
            document.getElementById('txtCatchupTimeShiftMinutes').value =
                config.CatchupTimeShiftMinutes != null ? config.CatchupTimeShiftMinutes : 0;

            self.updateLiveTvVisibility();
            self.updateCatchupVisibility();
            self.showTunerChoice();
            self.checkDuplicateTuner();
            self.updateEmptyState();

            // Update Live TV URLs
            self.updateLiveTvUrls();

            Dashboard.hideLoadingMsg();

            // Live categories auto-load (uses provider 0 credentials). Meaningful in both modes that
            // read the category list - and required in them, because saveConfig reads the selection
            // back off these checkboxes. See getLiveCategoryIdsForSave.
            var p0 = self.providers[0];
            if (p0 && p0.BaseUrl && p0.Username && (liveMode === 'Custom' || liveMode === 'ExcludeSelected')) {
                self.loadLiveCategories();
            }
        });

        this.loadSyncStatus();
        this.checkRunningSync();
        this.loadDashboard();
    },

    saveConfig: function () {
        const self = this;

        // Flush current UI state into providers array before saving
        self.updateActiveProviderFromUI();

        // Refuse a Multiple folder mode config that assigns no categories to any folder. Nothing
        // would sync, and before GitHub #78 it did the opposite and ingested the provider's whole
        // catalogue into the library root. Either way the user did not ask for it, so say so here
        // rather than letting them find out from a sync result.
        var emptyFolderContent = self.findEmptyFolderModeContent();
        if (emptyFolderContent) {
            Dashboard.alert(
                emptyFolderContent + ' is set to Multiple folder mode but no category is assigned ' +
                'to any folder, so nothing would sync.\n\n' +
                'Assign categories to your folders, or switch to Single folder mode.\n\n' +
                'Nothing has been saved.');
            return;
        }

        Dashboard.showLoadingMsg();

        ApiClient.getPluginConfiguration(this.pluginUniqueId).then(function (config) {
            // Write providers array
            config.Providers = self.providers;

            // Global settings only
            config.SyncIntervalMinutes = parseInt(document.getElementById('txtSyncInterval').value) || 60;
            config.TriggerLibraryScan = document.getElementById('chkTriggerScan').checked;
            config.EnableMetadataLookup = document.getElementById('chkEnableMetadataLookup').checked;
            config.GenreLanguage = document.getElementById('selGenreLanguage').value || '';
            config.GenreMappings = document.getElementById('txtGenreMappings').value;
            config.OmitGenresWhenTmdbIdKnown = document.getElementById('chkOmitGenresWhenTmdbIdKnown').checked;
            config.EnableLibraryBadge = document.getElementById('chkEnableLibraryBadge').checked;
            config.LibraryBadgeText = (document.getElementById('txtLibraryBadgeText').value || '').trim() || 'IPTV';
            config.LibraryBadgeCorner = document.getElementById('selLibraryBadgeCorner').value || 'BottomRight';
            config.LibraryBadgeOnMovies = document.getElementById('chkLibraryBadgeOnMovies').checked;
            config.LibraryBadgeOnSeries = document.getElementById('chkLibraryBadgeOnSeries').checked;
            config.LibraryBadgeOnSeasons = document.getElementById('chkLibraryBadgeOnSeasons').checked;
            config.LibraryBadgeOnEpisodes = document.getElementById('chkLibraryBadgeOnEpisodes').checked;
            config.UseBetaChannel = document.getElementById('chkUseBetaChannel').checked;
            config.MetadataParallelism = parseInt(document.getElementById('txtMetadataParallelism').value) || 3;

            // Schedule settings
            config.SyncScheduleType = document.getElementById('selSyncScheduleType').value;
            var dailyHour = parseInt(document.getElementById('selSyncDailyHour').value, 10);
            config.SyncDailyHour = Number.isNaN(dailyHour) ? 3 : dailyHour;
            config.SyncDailyMinute = parseInt(document.getElementById('selSyncDailyMinute').value) || 0;

            // Live TV settings
            config.EnableLiveTv = document.getElementById('chkEnableLiveTv').checked;
            config.EnableNativeTuner = document.getElementById('chkEnableNativeTuner').checked;
            config.EnableEpg = document.getElementById('chkEnableEpg').checked;
            config.PreferPortraitProgramImages = document.getElementById('chkPreferPortraitProgramImages').checked;
            config.IncludeProgramImages = document.getElementById('chkIncludeProgramImages').checked;
            config.LiveTvOutputFormat = document.getElementById('selLiveTvOutputFormat').value;
            config.IncludeAdultChannels = document.getElementById('chkIncludeAdultChannels').checked;
            config.M3UCacheMinutes = parseInt(document.getElementById('txtM3UCacheMinutes').value) || 15;
            config.EpgCacheMinutes = parseInt(document.getElementById('txtEpgCacheMinutes').value) || 30;
            // 0 means "off" for these, so it must not fall back to the default.
            var keepLastHours = parseInt(document.getElementById('txtEpgKeepLastHours').value, 10);
            config.EpgKeepLastHours = isNaN(keepLastHours) ? 24 : keepLastHours;
            var loadWait = parseInt(document.getElementById('txtLiveTvLoadWaitSeconds').value, 10);
            config.LiveTvLoadWaitSeconds = isNaN(loadWait) ? 30 : loadWait;
            var failureCooldown = parseInt(document.getElementById('txtLiveTvFailureCooldownSeconds').value, 10);
            config.LiveTvFailureCooldownSeconds = isNaN(failureCooldown) ? 60 : failureCooldown;
            config.EpgDaysToFetch = parseInt(document.getElementById('txtEpgDaysToFetch').value) || 2;
            config.EpgParallelism = parseInt(document.getElementById('txtEpgParallelism').value) || 5;
            config.SelectedLiveCategoryIds = self.getLiveCategoryIdsForSave();
            config.ExcludedLiveStreamIds = self.excludedLiveStreamIds.slice();

            var checkedMode = document.querySelector('input[name="LiveChannelMode"]:checked');
            config.LiveChannelMode = checkedMode ? checkedMode.value : 'IncludeAll';

            // Title cleaning
            config.EnableChannelNameCleaning = document.getElementById('chkEnableChannelNameCleaning').checked;
            config.LiveTvNumberByCategory = document.getElementById('chkLiveTvNumberByCategory').checked;
            config.LiveTvCategoryAsTag = document.getElementById('chkLiveTvCategoryAsTag').checked;
            config.LiveTvTreatAsLocal = document.getElementById('chkLiveTvTreatAsLocal').checked;
            config.ChannelRemoveTerms = document.getElementById('txtChannelRemoveTerms').value;

            // Channel overrides
            config.ChannelOverrides = document.getElementById('txtChannelOverrides').value;

            // Catch-up
            config.LiveTvEndpointAllowedIps = document.getElementById('txtLiveTvEndpointAllowedIps').value;
            config.PublishLiveTvPlaylists = document.getElementById('chkPublishLiveTvPlaylists').checked;
            config.EnableCatchup = document.getElementById('chkEnableCatchup').checked;
            config.CatchupDays = parseInt(document.getElementById('txtCatchupDays').value) || 7;
            config.EmitCredentialedCatchupSource = document.getElementById('chkEmitCredentialedCatchupSource').checked;
            config.ShowCatchupInJellyfin = document.getElementById('chkShowCatchupInJellyfin').checked;
            var catchupBlock = parseInt(document.getElementById('txtCatchupBlockMinutes').value);
            config.CatchupBlockMinutes = isNaN(catchupBlock) ? 30 : catchupBlock;
            var catchupShift = parseInt(document.getElementById('txtCatchupTimeShiftMinutes').value);
            config.CatchupTimeShiftMinutes = isNaN(catchupShift) ? 0 : catchupShift;

            ApiClient.updatePluginConfiguration(self.pluginUniqueId, config).then(function () {
                self.updateEmptyState();
                Dashboard.processPluginConfigurationUpdateResult();
            });
        });
    },

    // Parse folder mappings string into array of folder definitions
    parseFolderMappings: function (mappingsStr) {
        var result = [];
        if (!mappingsStr) return result;

        var lines = mappingsStr.split('\n');
        for (var i = 0; i < lines.length; i++) {
            var line = lines[i].trim();
            if (!line) continue;

            var eqIdx = line.indexOf('=');
            if (eqIdx <= 0) continue;

            var name = line.substring(0, eqIdx).trim();
            var idsStr = line.substring(eqIdx + 1).trim();
            var ids = [];

            var idParts = idsStr.split(',');
            for (var j = 0; j < idParts.length; j++) {
                var id = parseInt(idParts[j].trim());
                if (!isNaN(id)) {
                    ids.push(id);
                }
            }

            if (name && ids.length > 0) {
                result.push({ name: name, categoryIds: ids });
            }
        }
        return result;
    },

    // Build folder mappings string from folder definitions
    buildFolderMappings: function (definitions) {
        var lines = [];
        for (var i = 0; i < definitions.length; i++) {
            var def = definitions[i];
            if (def.name && def.categoryIds.length > 0) {
                lines.push(def.name + '=' + def.categoryIds.join(','));
            }
        }
        return lines.join('\n');
    },

    // Returns a "<Provider> / <Content>" label for the first provider whose Multiple folder mode
    // configuration assigns no categories at all, or null when every provider is fine. Reads the
    // mappings rather than Selected*CategoryIds because the mappings are what the sync now filters
    // on (GitHub #78). Every provider is checked, not just the active one: switching providers
    // flushes the outgoing one into this.providers, so a broken config can be sitting there
    // unsaved while a different provider is on screen.
    // Call only after updateActiveProviderFromUI, so this sees what would actually be persisted.
    findEmptyFolderModeContent: function () {
        for (var i = 0; i < this.providers.length; i++) {
            var p = this.providers[i];
            if (!p) {
                continue;
            }
            var label = p.Name || ('Provider ' + (i + 1));

            // Only complain about content the provider actually syncs. Without the Sync* check,
            // someone who turns Movies off while its folder mode happens to be Multiple would be
            // blocked out of saving anything at all, with no way through but changing a setting
            // that no longer matters. Compared against false, not truthiness, because a provider
            // object written by an older UI may not carry the field.
            if (p.SyncMovies !== false && p.MovieFolderMode === 'Multiple' && !p.MovieFolderMappings) {
                return label + ' / Movies';
            }
            if (p.SyncSeries !== false && p.SeriesFolderMode === 'Multiple' && !p.SeriesFolderMappings) {
                return label + ' / Series';
            }
        }
        return null;
    },

    // Get all category IDs from folder definitions
    getAllCategoryIdsFromFolders: function (type) {
        var definitions = type === 'vod' ? this.vodFolderDefinitions : this.seriesFolderDefinitions;
        var allIds = [];
        for (var i = 0; i < definitions.length; i++) {
            for (var j = 0; j < definitions[i].categoryIds.length; j++) {
                var id = definitions[i].categoryIds[j];
                if (allIds.indexOf(id) === -1) {
                    allIds.push(id);
                }
            }
        }
        return allIds;
    },

    // Update folder definitions from UI checkboxes
    updateFolderDefinitionsFromUI: function (type) {
        var definitions = type === 'vod' ? this.vodFolderDefinitions : this.seriesFolderDefinitions;
        var listId = type === 'vod' ? 'vodFolderList' : 'seriesFolderList';
        var container = document.getElementById(listId);
        if (!container) {
            return;
        }
        var folderItems = container.querySelectorAll('.folder-item');

        // renderFolderList short-circuits to a "Load categories first" placeholder when the
        // category fetch has not resolved (or failed), so an empty node list here means the folder
        // UI was never drawn - not that the user removed every folder. Clearing the definitions in
        // that case silently destroys a saved folder configuration and drops the provider into
        // "no categories assigned", which is the state that used to sync the whole catalogue into
        // the library root (GitHub #78).
        if (folderItems.length === 0 && definitions.length > 0) {
            return;
        }

        definitions.length = 0; // Clear array

        folderItems.forEach(function (item, index) {
            var nameInput = item.querySelector('.folder-name-input');
            var checkboxes = item.querySelectorAll('input[type="checkbox"]:checked');
            var categoryIds = [];

            checkboxes.forEach(function (cb) {
                categoryIds.push(parseInt(cb.getAttribute('data-category-id')));
            });

            if (nameInput && nameInput.value.trim()) {
                definitions.push({
                    name: nameInput.value.trim(),
                    categoryIds: categoryIds
                });
            }
        });
    },

    // Update visibility based on folder mode.
    //
    // fromModeSwitch marks the two folder-mode dropdowns as the caller. Only then may the flat
    // category list be seeded from the folder assignments - see the Single branch below.
    updateFolderModeVisibility: function (type, fromModeSwitch) {
        var modeSelect = document.getElementById(type === 'vod' ? 'selMovieFolderMode' : 'selSeriesFolderMode');
        var categoriesModeSection = document.getElementById(type === 'vod' ? 'movieCategoriesModeContainer' : 'seriesCategoriesModeContainer');
        var singleSection = document.getElementById(type === 'vod' ? 'vodSingleFolderSection' : 'seriesSingleFolderSection');
        var multiSection = document.getElementById(type === 'vod' ? 'vodMultiFolderSection' : 'seriesMultiFolderSection');

        var mode = modeSelect.value;

        if (mode === 'Multiple') {
            singleSection.style.display = 'none';
            categoriesModeSection.style.display = 'none';
            multiSection.style.display = 'block';
            this.renderFolderList(type);
        } else {
            singleSection.style.display = 'block';
            categoriesModeSection.style.display = 'block';
            multiSection.style.display = 'none';

            // Multiple folder mode never renders this list, so arriving here from it leaves an
            // empty container. Saving an empty container writes "no categories selected", which
            // means sync everything - the same failure as GitHub #78, hit while the user is
            // narrowing their config. Mirror what the Multiple branch above does.
            var selected = type === 'vod' ? this.selectedVodCategoryIds : this.selectedSeriesCategoryIds;

            // In Multiple folder mode the user's category choices live in the folder assignments,
            // not in this flat list, and any config last saved before the #78 fix carries an empty
            // SelectedVodCategoryIds. Seeding the repaint from that field alone paints every box
            // unticked over a real selection, and the save that follows means "sync everything"
            // (GitHub #81).
            //
            // Gated on an actual mode switch: loadProviderIntoUI also calls this, before the folder
            // UI has been drawn and with the render discarded a few lines later, so seeding there
            // would only mutate state nobody asked to change.
            //
            // Not an emby-checkbox problem, whatever the issue says. Measured against the real
            // component on 10.11, the checked attribute and property both survive insertion on
            // every path, including from inside a change dispatch.
            if (fromModeSwitch && (!selected || selected.length === 0)) {
                this.updateFolderDefinitionsFromUI(type);
                var fromFolders = this.getAllCategoryIdsFromFolders(type);
                if (fromFolders.length > 0) {
                    selected = fromFolders;
                    if (type === 'vod') {
                        this.selectedVodCategoryIds = fromFolders;
                    } else {
                        this.selectedSeriesCategoryIds = fromFolders;
                    }
                }
            }

            this.renderCategoryList(
                type,
                type === 'vod' ? this.vodCategories : this.seriesCategories,
                selected);
        }
    },

    // Add a new folder definition
    addFolder: function (type) {
        var definitions = type === 'vod' ? this.vodFolderDefinitions : this.seriesFolderDefinitions;
        definitions.push({ name: '', categoryIds: [] });
        this.renderFolderList(type);
    },

    // Remove a folder definition
    removeFolder: function (type, index) {
        var definitions = type === 'vod' ? this.vodFolderDefinitions : this.seriesFolderDefinitions;
        definitions.splice(index, 1);
        this.renderFolderList(type);
    },

    // Render the folder list for multi-folder mode
    renderFolderList: function (type) {
        var definitions = type === 'vod' ? this.vodFolderDefinitions : this.seriesFolderDefinitions;
        var categories = type === 'vod' ? this.vodCategories : this.seriesCategories;
        var listId = type === 'vod' ? 'vodFolderList' : 'seriesFolderList';
        var container = document.getElementById(listId);

        if (categories.length === 0) {
            container.innerHTML = '<div class="fieldDescription">Load categories first to configure folders.</div>';
            return;
        }

        var html = '';
        var self = this;

        definitions.forEach(function (folder, folderIndex) {
            html += '<div class="folder-item" data-folder-index="' + folderIndex + '">';
            html += '<div class="folder-item-header">';
            html += '<input type="text" class="folder-name-input" placeholder="Folder name (e.g., Kids)" value="' + self.escapeHtml(folder.name) + '" style="padding: 8px; border-radius: 4px; border: 1px solid rgba(255,255,255,0.2); background: rgba(0,0,0,0.3); color: #fff;"/>';
            html += '<button type="button" class="raised" onclick="XtreamLibraryConfig.removeFolder(\'' + type + '\', ' + folderIndex + ')" style="background: #c0392b; padding: 8px 12px; border: none; border-radius: 4px; color: #fff; cursor: pointer;">Remove</button>';
            html += '</div>';
            html += '<div class="category-list">';

            categories.forEach(function (category, catIndex) {
                var isChecked = folder.categoryIds.indexOf(category.CategoryId) !== -1 ? 'checked' : '';
                var checkboxId = type + '_folder' + folderIndex + '_cat' + category.CategoryId;
                html += '<div class="checkboxContainer">';
                html += '<label class="emby-checkbox-label">';
                html += '<input type="checkbox" id="' + checkboxId + '" ';
                html += 'data-category-id="' + category.CategoryId + '" ';
                html += 'data-folder-index="' + folderIndex + '" ';
                html += 'data-category-index="' + catIndex + '" ' + isChecked + '/>';
                html += '<span>' + self.escapeHtml(category.CategoryName) + ' <small style="opacity:0.5;">(ID: ' + category.CategoryId + ')</small></span>';
                html += '</label>';
                html += '</div>';
            });

            html += '</div>';
            html += '</div>';
        });

        if (definitions.length === 0) {
            html += '<div class="fieldDescription">No folders defined. Click "Add Folder" to create one.</div>';
        }

        container.innerHTML = html;

        // Add shift+click support for each folder's category list
        definitions.forEach(function (folder, folderIndex) {
            var folderItem = container.querySelector('.folder-item[data-folder-index="' + folderIndex + '"]');
            if (folderItem) {
                var checkboxes = folderItem.querySelectorAll('input[type="checkbox"]');
                var lastClickedIdx = null;

                checkboxes.forEach(function (checkbox) {
                    checkbox.addEventListener('click', function (e) {
                        var currentIdx = parseInt(checkbox.getAttribute('data-category-index'));
                        if (e.shiftKey && lastClickedIdx !== null && lastClickedIdx !== currentIdx) {
                            var start = Math.min(lastClickedIdx, currentIdx);
                            var end = Math.max(lastClickedIdx, currentIdx);
                            var newState = checkbox.checked;
                            for (var i = start; i <= end; i++) {
                                checkboxes[i].checked = newState;
                            }
                        }
                        lastClickedIdx = currentIdx;
                    });
                });
            }
        });
    },

    /**
     * GitHub #100. What is wrong with a Base URL, in words, or null when nothing is.
     *
     * Returns { fatal, message }. Reporting the browser's own exception is no use here: its
     * message is the string "Invalid URL" and nothing else, whatever went wrong. What identifies
     * the problem is the value it choked on, because the things that actually reach this field are
     * invisible on screen. A zero-width space pasted out of a web page, a Cyrillic character that
     * looks Latin, a full-width colon. Two of those three do not even throw: the host quietly
     * becomes something else, and the connection then fails against a name nobody typed. So the
     * host is compared before and after parsing as well, and that one is not fatal, because a
     * genuine international domain name reaches the same branch and must stay testable.
     *
     * @param {string} value The Base URL as typed, already trimmed.
     * @returns {?{fatal: boolean, message: string}} The problem, or null.
     */
    describeBaseUrlProblem: function (value) {
        if (!value) {
            return { fatal: true, message: 'Enter a Base URL, including the protocol: http:// or https://' };
        }

        var parsed;
        try {
            parsed = new URL(value);
        } catch (e) {
            var detail = (e && e.message) ? e.message : 'no detail from the browser';
            return {
                fatal: true,
                message: 'Could not read "' + value + '" as a URL (' + detail
                    + '). Check for a stray space or a character copied in from a web page.',
            };
        }

        if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
            return {
                fatal: true,
                message: 'Base URL has to start with http:// or https://. "' + value + '" was read as "'
                    + parsed.protocol.replace(/:$/, '') + '".',
            };
        }

        var typedAuthority = value.replace(/^[^:]+:\/\//, '').split(/[/?#]/)[0];
        var typedHost = typedAuthority.split('@').pop().replace(/:\d*$/, '').toLowerCase();
        if (typedHost && typedHost !== parsed.hostname) {
            return {
                fatal: false,
                message: 'Note: the host reads as "' + parsed.hostname + '", not "' + typedHost
                    + '" as typed. If that is not an international domain name you meant to use, retype the host by hand.',
            };
        }

        return null;
    },

    testConnection: function () {
        const self = this;
        const statusSpan = document.getElementById('connectionStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Testing...</span>';

        const baseUrl = document.getElementById('txtBaseUrl').value.trim().replace(/\/$/, '');

        // GitHub #100. A problem worth stopping for is reported instead of the test; one that only
        // might be a problem rides along with the failure message, so a deliberate international
        // domain name is not blocked from being tested.
        const urlProblem = this.describeBaseUrlProblem(baseUrl);
        if (urlProblem && urlProblem.fatal) {
            statusSpan.innerHTML = '<span style="color: red;">' + this.escapeHtml(urlProblem.message) + '</span>';
            return;
        }

        const hostNote = urlProblem ? ' ' + urlProblem.message : '';

        const credentials = {
            BaseUrl: baseUrl,
            Username: document.getElementById('txtUsername').value.trim(),
            Password: document.getElementById('txtPassword').value.trim()
        };

        fetch(ApiClient.getUrl('XtreamLibrary/TestConnection'), {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            },
            body: JSON.stringify(credentials)
        }).then(function (response) {
            return response.json();
        }).then(function (data) {
            if (data.Success) {
                statusSpan.innerHTML = '<span style="color: green;">' + self.escapeHtml(data.Message) + '</span>';
            } else {
                statusSpan.innerHTML = '<span style="color: red;">' + self.escapeHtml(data.Message + hostNote) + '</span>';
            }
        }).catch(function (error) {
            console.error('TestConnection error:', error);
            statusSpan.innerHTML = '<span style="color: red;">'
                + self.escapeHtml('Connection failed: ' + (error.message || 'Check console for details') + hostNote)
                + '</span>';
        });
    },

    progressInterval: null,
    isSyncing: false,

    runSync: function () {
        const statusSpan = document.getElementById('syncStatus');
        const syncBtn = document.getElementById('btnManualSync');
        const self = this;

        self.isSyncing = true;
        syncBtn.querySelector('span').textContent = 'Cancel Sync';
        syncBtn.style.background = '#c0392b';

        // Start sync in background
        fetch(ApiClient.getUrl('XtreamLibrary/Sync'), {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json();
        }).then(function (data) {
            if (data.Success) {
                // Sync started successfully, begin polling for progress and completion
                statusSpan.innerHTML = '<span style="color: orange;">Sync started...</span>';
                self.startProgressPolling();
                self.pollForCompletion();
            } else if (data.Message && data.Message.includes('already in progress')) {
                // Sync already running, just start polling
                statusSpan.innerHTML = '<span style="color: orange;">Sync already in progress...</span>';
                self.startProgressPolling();
                self.pollForCompletion();
            } else {
                self.resetSyncButton();
                statusSpan.innerHTML = '<span style="color: red;">Failed to start sync: ' + XtreamLibraryConfig.escapeHtml(data.Message || 'Unknown error') + '</span>';
            }
        }).catch(function (error) {
            self.resetSyncButton();
            console.error('Sync error:', error);
            statusSpan.innerHTML = '<span style="color: red;">Sync failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console for details') + '</span>';
        });
    },

    pollForCompletion: function () {
        const self = this;
        const statusSpan = document.getElementById('syncStatus');

        self.completionInterval = setInterval(function () {
            fetch(ApiClient.getUrl('XtreamLibrary/Progress'), {
                method: 'GET',
                headers: {
                    'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
                }
            }).then(function (r) {
                return r.ok ? r.json() : null;
            }).then(function (progress) {
                if (!progress || !progress.IsRunning) {
                    // Sync finished, stop polling and fetch final status
                    self.stopCompletionPolling();
                    self.stopProgressPolling();
                    self.resetSyncButton();
                    self.loadSyncStatus();
                    // Check if it was success or failure
                    fetch(ApiClient.getUrl('XtreamLibrary/Status'), {
                        method: 'GET',
                        headers: {
                            'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
                        }
                    }).then(function (r) {
                        return r.ok ? r.json() : null;
                    }).then(function (result) {
                        if (result) {
                            var skipped = self.orphanSkipSummary(result);
                            if (result.Success && skipped) {
                                // The one moment the user is definitely looking at the page, so
                                // a blocked cleanup must not read as an unqualified success.
                                statusSpan.innerHTML = '<span style="color: #e0c882;">Sync completed, but cleanup of '
                                    + skipped.total.toLocaleString() + ' orphaned files was skipped - see Last Sync below.</span>';
                            } else if (result.Success) {
                                statusSpan.innerHTML = '<span style="color: green;">Sync completed!</span>';
                            } else if (result.Error && result.Error.toLowerCase().includes('cancel')) {
                                statusSpan.innerHTML = '<span style="color: orange;">Sync was cancelled.</span>';
                            } else {
                                statusSpan.innerHTML = '<span style="color: red;">Sync failed: ' + XtreamLibraryConfig.escapeHtml(result.Error || 'Unknown error') + '</span>';
                            }
                        }
                    });
                }
            }).catch(function () {});
        }, 1000);
    },

    stopCompletionPolling: function () {
        if (this.completionInterval) {
            clearInterval(this.completionInterval);
            this.completionInterval = null;
        }
    },

    cancelSync: function () {
        const statusSpan = document.getElementById('syncStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Cancelling sync...</span>';

        fetch(ApiClient.getUrl('XtreamLibrary/Cancel'), {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json();
        }).catch(function (error) {
            console.error('Cancel error:', error);
        });
    },

    resetSyncButton: function () {
        const syncBtn = document.getElementById('btnManualSync');
        this.isSyncing = false;
        syncBtn.querySelector('span').textContent = 'Run Sync Now';
        syncBtn.style.background = '';
    },

    startProgressPolling: function () {
        const self = this;
        const statusSpan = document.getElementById('syncStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Starting sync...</span>';

        self.progressInterval = setInterval(function () {
            fetch(ApiClient.getUrl('XtreamLibrary/Progress'), {
                method: 'GET',
                headers: {
                    'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
                }
            }).then(function (r) {
                return r.ok ? r.json() : null;
            }).then(function (progress) {
                if (progress && progress.IsRunning) {
                    self.displayProgress(progress);
                }
            }).catch(function () {});
        }, 500);
    },

    stopProgressPolling: function () {
        if (this.progressInterval) {
            clearInterval(this.progressInterval);
            this.progressInterval = null;
        }
    },

    displayProgress: function (progress) {
        const statusSpan = document.getElementById('syncStatus');
        let html = '<br/><span style="color: orange;">';
        if (progress.MoviePhase || progress.SeriesPhase) {
            if (progress.MoviePhase) html += this.escapeHtml(progress.MoviePhase);
            if (progress.SeriesPhase) {
                if (progress.MoviePhase) html += '<br/>';
                html += this.escapeHtml(progress.SeriesPhase);
            }
        } else {
            html += this.escapeHtml(progress.Phase);
        }
        if (progress.CurrentItem) {
            html += ': ' + this.escapeHtml(progress.CurrentItem);
        }
        if (progress.TotalCategories > 0) {
            html += '<br/>Batches: ' + progress.CategoriesProcessed + '/' + progress.TotalCategories;
        }
        if (progress.TotalItems > 0) {
            html += ' | Items: ' + progress.ItemsProcessed + '/' + progress.TotalItems;
        }
        if (progress.LiveTvPhase) {
            html += '<br/>' + this.escapeHtml(progress.LiveTvPhase);
        }
        const created = [];
        if (progress.MoviesCreated > 0) created.push(progress.MoviesCreated + ' movies');
        if (progress.EpisodesCreated > 0) created.push(progress.EpisodesCreated + ' episodes');
        if ((progress.ChannelsCreated || 0) > 0) created.push(progress.ChannelsCreated + ' channels');
        if (created.length > 0) {
            html += '<br/>Created: ' + created.join(', ');
        }
        const updated = [];
        if ((progress.MoviesUpdated || 0) > 0) updated.push(progress.MoviesUpdated + ' movies');
        if ((progress.EpisodesUpdated || 0) > 0) updated.push(progress.EpisodesUpdated + ' episodes');
        if ((progress.ChannelsUpdated || 0) > 0) updated.push(progress.ChannelsUpdated + ' channels');
        if (updated.length > 0) {
            html += '<br/>Updated: ' + updated.join(', ');
        }
        html += '</span>';
        statusSpan.innerHTML = html;
    },

    loadSyncStatus: function () {
        const self = this;
        ApiClient.fetch({
            url: ApiClient.getUrl('XtreamLibrary/Status'),
            type: 'GET',
            dataType: 'json'
        }).then(function (response) {
            if (response && typeof response.json === 'function') {
                return response.json();
            }
            return response;
        }).then(function (data) {
            if (data) {
                self.displaySyncResult(data);
            }
        }).catch(function () {});
    },

    checkRunningSync: function () {
        const self = this;
        fetch(ApiClient.getUrl('XtreamLibrary/Progress'), {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (r) {
            return r.ok ? r.json() : null;
        }).then(function (progress) {
            if (progress && progress.IsRunning) {
                var syncBtn = document.getElementById('btnManualSync');
                self.isSyncing = true;
                syncBtn.querySelector('span').textContent = 'Cancel Sync';
                syncBtn.style.background = '#c0392b';
                self.displayProgress(progress);
                self.startProgressPolling();
                self.pollForCompletion();
            }
        }).catch(function () {});
    },

    formatDuration: function (startTime, endTime) {
        var start = new Date(startTime);
        var end = new Date(endTime);
        var ms = end - start;
        if (ms < 0) return '0s';
        var seconds = Math.floor(ms / 1000);
        var minutes = Math.floor(seconds / 60);
        var hours = Math.floor(minutes / 60);
        seconds = seconds % 60;
        minutes = minutes % 60;
        if (hours > 0) return hours + 'h ' + minutes + 'm ' + seconds + 's';
        if (minutes > 0) return minutes + 'm ' + seconds + 's';
        return seconds + 's';
    },

    /**
     * Describes a run whose orphan cleanup was blocked by the safety threshold, or null when
     * nothing was blocked. A blocked run still reports Success with 0 deleted and 0 errors, which
     * is byte-identical to a genuinely clean run, so the counts have to be spelled out (GitHub #77).
     */
    orphanSkipSummary: function (result) {
        if (!result) return null;

        var movies = result.MovieOrphansSkipped || 0;
        var episodes = result.EpisodeOrphansSkipped || 0;
        var total = movies + episodes;
        if (total === 0) return null;

        var examined = (result.MovieOrphansExamined || 0) + (result.EpisodeOrphansExamined || 0);
        return {
            total: total,
            movies: movies,
            episodes: episodes,
            ratioPct: examined > 0 ? Math.round((total / examined) * 100) : null,
            thresholdPct: Math.round((result.OrphanSafetyThresholdApplied || 0) * 100)
        };
    },

    displaySyncResult: function (result) {
        const infoDiv = document.getElementById('lastSyncInfo');
        if (!result) {
            infoDiv.innerHTML = '';
            this.updateFailedItemsDisplay([]);
            return;
        }

        const orphanSkip = this.orphanSkipSummary(result);
        const startTime = new Date(result.StartTime).toLocaleString();
        let status;
        if (!result.Success) {
            status = '<span style="color: red;">Failed</span>';
        } else if (orphanSkip) {
            status = '<span style="color: #e0c882;">Completed with warnings</span>';
        } else {
            status = '<span style="color: green;">Success</span>';
        }

        const duration = this.formatDuration(result.StartTime, result.EndTime);

        // Sync type badge
        var syncBadge = '';
        if (result.WasIncrementalSync) {
            syncBadge = '<span style="background: #1a5276; color: #85c1e9; padding: 2px 8px; border-radius: 4px; font-size: 0.85em; margin-left: 8px;">Incremental</span>';
        } else {
            syncBadge = '<span style="background: #1e3a1e; color: #82e0aa; padding: 2px 8px; border-radius: 4px; font-size: 0.85em; margin-left: 8px;">Full Sync</span>';
        }

        let html = '<strong>Last Sync:</strong> ' + startTime + ' - ' + status + syncBadge;
        html += '<br/><span style="color: #aaa;">Duration: ' + duration + '</span>';

        if (orphanSkip) {
            var parts = [];
            if (orphanSkip.movies > 0) parts.push(orphanSkip.movies.toLocaleString() + ' movies');
            if (orphanSkip.episodes > 0) parts.push(orphanSkip.episodes.toLocaleString() + ' episodes');
            var ratioText = orphanSkip.ratioPct !== null
                ? orphanSkip.ratioPct + '% of the library, over the ' + orphanSkip.thresholdPct + '% safety limit'
                : 'over the ' + orphanSkip.thresholdPct + '% safety limit';

            html += '<div class="sync-warning-panel">';
            html += '<div class="sync-warning-title">Skipped cleanup of ' + orphanSkip.total.toLocaleString() + ' orphaned files (' + ratioText + ')</div>';
            html += '<div class="sync-warning-detail">' + parts.join(' and ') + ' are still on disk but no longer offered by the provider. ';
            html += 'They stay until the cause is fixed or Orphan Safety Threshold is raised in the provider settings. ';
            html += 'A high ratio usually means a provider outage or a changed base URL - check before raising the limit.</div>';
            html += '</div>';
        }

        // Items whose category failed to load or came back empty this run, kept instead of
        // deleted (GitHub #171). The log names the categories.
        var keptMovies = result.MoviesKeptForUnreadCategories || 0;
        var keptSeries = result.SeriesKeptForUnreadCategories || 0;
        if (keptMovies + keptSeries > 0) {
            var keptParts = [];
            if (keptMovies > 0) keptParts.push(keptMovies.toLocaleString() + ' movies');
            if (keptSeries > 0) keptParts.push(keptSeries.toLocaleString() + ' series');
            html += '<div class="sync-warning-panel">';
            html += '<div class="sync-warning-title">Kept ' + keptParts.join(' and ') + ' from categories the provider did not list this time</div>';
            html += '<div class="sync-warning-detail">Those categories failed to load or came back empty. Their items stay until the categories answer again, or are removed once a category has been empty for longer than the full sync interval. The server log names the categories.</div>';
            html += '</div>';
        }

        html += '<br/><br/>';
        html += '<strong>Movies</strong><br/>';
        html += '&nbsp;&nbsp;Total: ' + (result.TotalMovies || (result.MoviesCreated + result.MoviesSkipped)) + '<br/>';
        html += '&nbsp;&nbsp;' + result.MoviesCreated + ' added' + ((result.MoviesUpdated || 0) > 0 ? ', ' + result.MoviesUpdated + ' updated' : '') + ', ' + (result.MoviesDeleted || 0) + ' deleted<br/><br/>';
        html += '<strong>Series</strong><br/>';
        html += '&nbsp;&nbsp;Total: ' + (result.TotalSeries || (result.SeriesCreated + result.SeriesSkipped) || 0) + '<br/>';
        html += '&nbsp;&nbsp;' + (result.SeriesCreated || 0) + ' added, ' + (result.SeriesDeleted || 0) + ' deleted<br/>';
        html += '&nbsp;&nbsp;Seasons: ' + (result.TotalSeasons || (result.SeasonsCreated + result.SeasonsSkipped) || 0) + ' total';
        html += ', ' + (result.SeasonsCreated || 0) + ' added, ' + (result.SeasonsDeleted || 0) + ' deleted<br/>';
        html += '&nbsp;&nbsp;Episodes: ' + (result.TotalEpisodes || (result.EpisodesCreated + result.EpisodesSkipped)) + ' total';
        html += ', ' + result.EpisodesCreated + ' added' + ((result.EpisodesUpdated || 0) > 0 ? ', ' + result.EpisodesUpdated + ' updated' : '') + ', ' + (result.EpisodesDeleted || 0) + ' deleted';

        // Live TV channel counts (shown when Live TV is enabled and any field is populated).
        var hasLiveTv = (result.TotalChannels || 0) > 0
            || (result.ChannelsCreated || 0) > 0
            || (result.ChannelsUpdated || 0) > 0
            || (result.ChannelsDeleted || 0) > 0
            || (result.ChannelsSkipped || 0) > 0;
        if (hasLiveTv) {
            html += '<br/><br/><strong>Live TV</strong><br/>';
            html += '&nbsp;&nbsp;Total: ' + (result.TotalChannels || ((result.ChannelsCreated || 0) + (result.ChannelsUpdated || 0) + (result.ChannelsSkipped || 0))) + ' channels<br/>';
            var parts = [];
            parts.push((result.ChannelsCreated || 0) + ' added');
            if ((result.ChannelsUpdated || 0) > 0) parts.push(result.ChannelsUpdated + ' updated');
            parts.push((result.ChannelsDeleted || 0) + ' deleted');
            html += '&nbsp;&nbsp;' + parts.join(', ');
        }

        if (result.Errors > 0) {
            html += '<br/><br/><span style="color: orange;"><strong>Errors:</strong> ' + result.Errors + '</span>';
        }
        if (result.Error) {
            html += '<br/><span style="color: red;"><strong>Error:</strong> ' + XtreamLibraryConfig.escapeHtml(result.Error) + '</span>';
        }

        infoDiv.innerHTML = html;
        this.updateFailedItemsDisplay(result.FailedItems || []);
    },

    updateFailedItemsDisplay: function (failedItems) {
        const btnRetry = document.getElementById('btnRetryFailed');
        const failedCount = document.getElementById('failedCount');
        const failedList = document.getElementById('failedItemsList');
        const failedContent = document.getElementById('failedItemsContent');

        if (failedItems.length > 0) {
            btnRetry.style.display = 'inline-block';
            failedCount.textContent = failedItems.length;
            failedList.style.display = 'block';

            let html = '<ul style="margin: 5px 0; padding-left: 20px;">';
            failedItems.forEach(function (item) {
                html += '<li><span style="color: orange;">' + XtreamLibraryConfig.escapeHtml(item.ItemType) + ':</span> ';
                html += XtreamLibraryConfig.escapeHtml(item.Name);
                if (item.ErrorMessage) {
                    html += ' <span style="color: #888;">(' + XtreamLibraryConfig.escapeHtml(item.ErrorMessage) + ')</span>';
                }
                html += '</li>';
            });
            html += '</ul>';
            failedContent.innerHTML = html;
        } else {
            btnRetry.style.display = 'none';
            failedList.style.display = 'none';
            failedContent.innerHTML = '';
        }
    },

    retryFailed: function () {
        const statusSpan = document.getElementById('syncStatus');
        const self = this;

        statusSpan.innerHTML = '<span style="color: orange;">Retrying failed items...</span>';

        // The retry runs as a sync in the background; follow it like a sync.
        fetch(ApiClient.getUrl('XtreamLibrary/RetryFailed'), {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json();
        }).then(function (data) {
            if (data.Success || (data.Message && data.Message.includes('already in progress'))) {
                statusSpan.innerHTML = '<span style="color: orange;">Retrying failed items: sync in progress...</span>';
                self.startProgressPolling();
                self.pollForCompletion();
            } else {
                statusSpan.innerHTML = '<span style="color: red;">Retry failed: ' + XtreamLibraryConfig.escapeHtml(data.Message || data.Error || 'Unknown error') + '</span>';
            }
        }).catch(function (error) {
            console.error('Retry error:', error);
            statusSpan.innerHTML = '<span style="color: red;">Retry failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console for details') + '</span>';
        });
    },

    loadVodCategories: function () {
        const statusSpan = document.getElementById('vodCategoryLoadStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Loading...</span>';
        const self = this;
        const generation = this.categoryLoadGeneration;

        fetch(ApiClient.getUrl('XtreamLibrary/Categories/Vod') + '?providerIndex=' + this.activeProviderIndex, {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (r) {
            return r.ok ? r.json() : Promise.reject(r);
        }).then(function (categories) {
            if (generation !== self.categoryLoadGeneration) {
                return;
            }

            self.vodCategories = categories || [];
            var mode = document.getElementById('selMovieFolderMode').value;
            if (mode === 'Single') {
                self.renderCategoryList('vod', self.vodCategories, self.selectedVodCategoryIds);
                document.getElementById('vodSingleFolderSection').style.display = 'block';
            } else {
                self.renderFolderList('vod');
                document.getElementById('vodMultiFolderSection').style.display = 'block';
            }
            statusSpan.innerHTML = '<span style="color: green;">Loaded ' + self.vodCategories.length + ' categories</span>';
        }).catch(function (error) {
            if (generation !== self.categoryLoadGeneration) {
                return;
            }

            console.error('Failed to load VOD categories:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed to load. Check credentials.</span>';
        });
    },

    loadSeriesCategories: function () {
        const statusSpan = document.getElementById('seriesCategoryLoadStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Loading...</span>';
        const self = this;
        const generation = this.categoryLoadGeneration;

        fetch(ApiClient.getUrl('XtreamLibrary/Categories/Series') + '?providerIndex=' + this.activeProviderIndex, {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (r) {
            return r.ok ? r.json() : Promise.reject(r);
        }).then(function (categories) {
            if (generation !== self.categoryLoadGeneration) {
                return;
            }

            self.seriesCategories = categories || [];
            var mode = document.getElementById('selSeriesFolderMode').value;
            if (mode === 'Single') {
                self.renderCategoryList('series', self.seriesCategories, self.selectedSeriesCategoryIds);
                document.getElementById('seriesSingleFolderSection').style.display = 'block';
            } else {
                self.renderFolderList('series');
                document.getElementById('seriesMultiFolderSection').style.display = 'block';
            }
            statusSpan.innerHTML = '<span style="color: green;">Loaded ' + self.seriesCategories.length + ' categories</span>';
        }).catch(function (error) {
            if (generation !== self.categoryLoadGeneration) {
                return;
            }

            console.error('Failed to load Series categories:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed to load. Check credentials.</span>';
        });
    },

    renderCategoryList: function (type, categories, selectedIds) {
        var listId;
        if (type === 'vod') {
            listId = 'vodCategoryList';
        } else if (type === 'series') {
            listId = 'seriesCategoryList';
        } else {
            listId = 'liveCategoryList';
        }
        const container = document.getElementById(listId);

        if (!categories || categories.length === 0) {
            container.innerHTML = '<div class="fieldDescription">No categories found.</div>';
            return;
        }

        let html = '';
        const self = this;
        categories.forEach(function (category, index) {
            const isChecked = selectedIds.indexOf(category.CategoryId) !== -1 ? 'checked' : '';
            const checkboxId = type + 'Cat_' + category.CategoryId;
            if (type === 'live') {
                const isExpanded = !!self.expandedLiveCategories[category.CategoryId];
                html += '<div class="live-cat-row" data-cat-id="' + category.CategoryId + '" data-category-name="' + self.escapeHtml(category.CategoryName) + '">';
                html += '<div style="display: flex; align-items: center;">';
                html += '<button type="button" class="live-cat-expand" data-cat-id="' + category.CategoryId + '" ';
                html += 'aria-label="Toggle channels" ';
                html += 'style="margin-right: 8px; background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; font-size: 0.85em; padding: 2px 8px; min-width: 24px; border-radius: 3px;">';
                html += isExpanded ? '▾' : '▸';
                html += '</button>';
                html += '<label class="emby-checkbox-label" style="flex: 1;">';
                html += '<input is="emby-checkbox" type="checkbox" id="' + checkboxId + '" ';
                html += 'data-category-id="' + category.CategoryId + '" data-category-type="' + type + '" ';
                html += 'data-index="' + index + '" ' + isChecked + '/>';
                html += '<span>' + self.escapeHtml(category.CategoryName) + ' <small style="opacity:0.5;">(ID: ' + category.CategoryId + ')</small></span>';
                html += '</label>';
                html += '</div>';
                html += '<div class="live-channel-list" data-cat-id="' + category.CategoryId + '" ';
                html += 'style="margin-left: 36px; margin-top: 4px; ' + (isExpanded ? '' : 'display: none;') + '"></div>';
                html += '</div>';
            } else {
                // vod / series: expandable row with a per-item panel (issue #54)
                const isExpanded = !!(self.expandedContentCategories[type] && self.expandedContentCategories[type][category.CategoryId]);
                html += '<div class="content-cat-row" data-cat-id="' + category.CategoryId + '" data-content-type="' + type + '">';
                html += '<div style="display: flex; align-items: center;">';
                html += '<button type="button" class="content-cat-expand" data-cat-id="' + category.CategoryId + '" data-content-type="' + type + '" ';
                html += 'aria-label="Toggle items" ';
                html += 'style="margin-right: 8px; background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; font-size: 0.85em; padding: 2px 8px; min-width: 24px; border-radius: 3px;">';
                html += isExpanded ? '▾' : '▸';
                html += '</button>';
                html += '<label class="emby-checkbox-label" style="flex: 1;">';
                html += '<input is="emby-checkbox" type="checkbox" id="' + checkboxId + '" ';
                html += 'data-category-id="' + category.CategoryId + '" data-category-type="' + type + '" ';
                html += 'data-index="' + index + '" ' + isChecked + '/>';
                html += '<span>' + self.escapeHtml(category.CategoryName) + ' <small style="opacity:0.5;">(ID: ' + category.CategoryId + ')</small></span>';
                html += '</label>';
                html += '</div>';
                html += '<div class="content-item-list" data-cat-id="' + category.CategoryId + '" data-content-type="' + type + '" ';
                html += 'style="margin-left: 36px; margin-top: 4px; ' + (isExpanded ? '' : 'display: none;') + '"></div>';
                html += '</div>';
            }
        });

        container.innerHTML = html;

        // Add shift+click range selection support — scoped to category checkboxes only.
        const checkboxes = container.querySelectorAll('input[data-category-type="' + type + '"]');
        checkboxes.forEach(function (checkbox) {
            checkbox.addEventListener('click', function (e) {
                const currentIndex = parseInt(checkbox.getAttribute('data-index'));
                const lastIndex = self.lastClickedIndex[type];

                if (e.shiftKey && lastIndex !== null && lastIndex !== currentIndex) {
                    const start = Math.min(lastIndex, currentIndex);
                    const end = Math.max(lastIndex, currentIndex);
                    const newState = checkbox.checked;
                    for (let i = start; i <= end; i++) {
                        checkboxes[i].checked = newState;
                    }
                    // Programmatic check assignment skips the 'change' event, so the counter
                    // needs an explicit nudge to reflect the range selection.
                    if (type === 'live') {
                        self.updateLiveCategoryCounter();
                    }
                }
                self.lastClickedIndex[type] = currentIndex;
            });
        });

        if (type === 'live') {
            container.querySelectorAll('.live-cat-expand').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    const catId = parseInt(btn.getAttribute('data-cat-id'));
                    self.toggleLiveCategory(catId, btn);
                });
            });

            // Update the counter whenever a category checkbox changes (including via shift+click,
            // since the synthetic state changes in the click handler don't fire change events).
            // Also re-render any expanded child panel so per-channel checkboxes track the new
            // category state (see renderLiveChannels for the categorySelected gating).
            checkboxes.forEach(function (cb) {
                cb.addEventListener('change', function () {
                    self.updateLiveCategoryCounter();
                    const catId = parseInt(cb.getAttribute('data-category-id'));
                    if (self.expandedLiveCategories[catId] && self.liveChannelsByCategory[catId]) {
                        self.renderLiveChannels(catId);
                    }
                });
            });

            // Auto-render channels for categories that were expanded before this re-render.
            Object.keys(self.expandedLiveCategories).forEach(function (catIdStr) {
                if (!self.expandedLiveCategories[catIdStr]) return;
                const catId = parseInt(catIdStr);
                const channels = self.liveChannelsByCategory[catId];
                if (channels) {
                    self.renderLiveChannels(catId);
                } else {
                    self.fetchLiveChannelsForCategory(catId);
                }
            });

            self.updateLiveCategoryCounter();
        }

        if (type === 'vod' || type === 'series') {
            container.querySelectorAll('.content-cat-expand').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    const catId = parseInt(btn.getAttribute('data-cat-id'));
                    self.toggleContentCategory(type, catId, btn);
                });
            });

            // When a category checkbox toggles, re-render any expanded panel so item
            // checkboxes follow the category's selected state.
            checkboxes.forEach(function (cb) {
                cb.addEventListener('change', function () {
                    const catId = parseInt(cb.getAttribute('data-category-id'));
                    if (self.expandedContentCategories[type][catId] && self.contentItemsByCategory[type][catId]) {
                        self.renderContentItems(type, catId);
                    }
                });
            });

            // Re-render panels that were expanded before this list was rebuilt.
            Object.keys(self.expandedContentCategories[type]).forEach(function (catIdStr) {
                if (!self.expandedContentCategories[type][catIdStr]) return;
                const catId = parseInt(catIdStr);
                if (self.contentItemsByCategory[type][catId]) {
                    self.renderContentItems(type, catId);
                } else {
                    self.fetchContentItemsForCategory(type, catId);
                }
            });
        }
    },

    toggleLiveCategory: function (categoryId, btn) {
        const self = this;
        const panel = document.querySelector('.live-channel-list[data-cat-id="' + categoryId + '"]');
        if (!panel) return;

        const isExpanded = !!self.expandedLiveCategories[categoryId];
        if (isExpanded) {
            self.expandedLiveCategories[categoryId] = false;
            panel.style.display = 'none';
            if (btn) btn.textContent = '▸';
            return;
        }

        self.expandedLiveCategories[categoryId] = true;
        panel.style.display = '';
        if (btn) btn.textContent = '▾';

        if (self.liveChannelsByCategory[categoryId]) {
            self.renderLiveChannels(categoryId);
        } else {
            self.fetchLiveChannelsForCategory(categoryId);
        }
    },

    fetchLiveChannelsForCategory: function (categoryId) {
        const self = this;
        const panel = document.querySelector('.live-channel-list[data-cat-id="' + categoryId + '"]');
        if (!panel) return;

        panel.innerHTML = '<div class="fieldDescription" style="padding: 4px 0;">Loading channels...</div>';

        fetch(ApiClient.getUrl('XtreamLibrary/Channels/Live?categoryId=' + encodeURIComponent(categoryId)), {
            headers: { 'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken() }
        })
            .then(function (r) {
                if (!r.ok) throw new Error('HTTP ' + r.status);
                return r.json();
            })
            .then(function (channels) {
                self.liveChannelsByCategory[categoryId] = channels || [];
                self.renderLiveChannels(categoryId);
            })
            .catch(function (error) {
                console.error('Failed to load channels for category ' + categoryId + ':', error);
                panel.innerHTML = '<div style="color: #d33; padding: 4px 0;">Failed to load channels. ' +
                    '<button type="button" class="live-channel-retry" data-cat-id="' + categoryId + '" ' +
                    'style="background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; padding: 2px 8px; margin-left: 8px; border-radius: 3px;">Retry</button></div>';
                const retry = panel.querySelector('.live-channel-retry');
                if (retry) {
                    retry.addEventListener('click', function () {
                        self.fetchLiveChannelsForCategory(categoryId);
                    });
                }
            });
    },

    renderLiveChannels: function (categoryId) {
        const self = this;
        const panel = document.querySelector('.live-channel-list[data-cat-id="' + categoryId + '"]');
        if (!panel) return;

        const channels = self.liveChannelsByCategory[categoryId] || [];
        if (channels.length === 0) {
            panel.innerHTML = '<div class="fieldDescription" style="padding: 4px 0;">No channels in this category.</div>';
            return;
        }

        const excluded = {};
        self.excludedLiveStreamIds.forEach(function (id) { excluded[id] = true; });

        // If the parent category doesn't sync, the whole category is skipped at sync time —
        // reflect that in the UI so per-channel checkboxes don't show as ticked when they
        // won't actually sync. Without this, Deselect-All-Categories clears the exclusion
        // list and every channel underneath would pop back on as "checked", which is what
        // Estarna reported on issue #46 against v1.35.1. A channel checkbox means "syncs" in
        // every mode, so it reads the category through the mode (GitHub #195).
        const categoryCb = document.querySelector(
            'input[data-category-type="live"][data-category-id="' + categoryId + '"]');
        const categorySyncs = categoryCb ? self.liveCategorySyncs(categoryCb.checked) : false;

        let html = '';
        html += '<div style="margin: 4px 0;">';
        html += '<button type="button" class="live-ch-select-all" data-cat-id="' + categoryId + '" ';
        html += 'style="background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; padding: 2px 8px; border-radius: 3px; margin-right: 6px;">Select all</button>';
        html += '<button type="button" class="live-ch-deselect-all" data-cat-id="' + categoryId + '" ';
        html += 'style="background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; padding: 2px 8px; border-radius: 3px;">Deselect all</button>';
        html += '<small style="opacity: 0.6; margin-left: 10px;">' + channels.length + ' channels</small>';
        if (!categorySyncs) {
            const note = self.getLiveChannelMode() === 'ExcludeSelected'
                ? 'Category is excluded — tick a channel to sync only that channel, or untick the category.'
                : 'Category is deselected — tick a channel or the category to include it.';
            html += '<small style="opacity: 0.6; margin-left: 10px; font-style: italic;">' + note + '</small>';
        }
        html += '</div>';

        channels.forEach(function (channel) {
            const isChecked = categorySyncs && !excluded[channel.StreamId] ? 'checked' : '';
            html += '<div class="checkboxContainer" style="margin: 2px 0;">';
            html += '<label class="emby-checkbox-label">';
            html += '<input is="emby-checkbox" type="checkbox" class="live-channel-cb" ';
            html += 'data-stream-id="' + channel.StreamId + '" ' + isChecked + '/>';
            html += '<span>' + self.escapeHtml(channel.Name || '(unnamed)');
            if (channel.Num) {
                html += ' <small style="opacity:0.5;">#' + channel.Num + '</small>';
            }
            html += '</span></label></div>';
        });

        panel.innerHTML = html;

        panel.querySelectorAll('.live-channel-cb').forEach(function (cb) {
            cb.addEventListener('change', function () {
                const streamId = parseInt(cb.getAttribute('data-stream-id'));
                self.setLiveChannelSynced(categoryId, streamId, cb.checked, categoryCb);
            });
        });

        const selectAll = panel.querySelector('.live-ch-select-all');
        if (selectAll) {
            selectAll.addEventListener('click', function () {
                if (categoryCb && !self.liveCategorySyncs(categoryCb.checked)) {
                    categoryCb.checked = !categoryCb.checked;
                    self.updateLiveCategoryCounter();
                }
                panel.querySelectorAll('.live-channel-cb').forEach(function (cb) {
                    if (!cb.checked) {
                        cb.checked = true;
                        self.updateLiveExclusion(parseInt(cb.getAttribute('data-stream-id')), false);
                    }
                });
            });
        }
        const deselectAll = panel.querySelector('.live-ch-deselect-all');
        if (deselectAll) {
            deselectAll.addEventListener('click', function () {
                panel.querySelectorAll('.live-channel-cb').forEach(function (cb) {
                    if (cb.checked) {
                        cb.checked = false;
                        self.updateLiveExclusion(parseInt(cb.getAttribute('data-stream-id')), true);
                    }
                });
            });
        }
    },

    /**
     * Whether a category's channels sync when its checkbox has the given state. A ticked category
     * means "sync" in Custom mode and "skip" in ExcludeSelected mode (#79), so the channel
     * checkboxes under it, which always mean "syncs", read it through the mode (GitHub #195).
     */
    liveCategorySyncs: function (categoryTicked) {
        return this.getLiveChannelMode() === 'ExcludeSelected' ? !categoryTicked : categoryTicked;
    },

    /**
     * A channel was ticked or unticked in an expanded category panel. Ticking one under a category
     * that does not sync switches the category on, and then only that channel may follow: its
     * siblings go on the exclusion list. Before, only the ticked channel came off the list, so
     * saving brought in the whole category (GitHub #195). Exclusions are by stream id and apply in
     * every category, so a sibling that already syncs through another loaded category is left alone.
     */
    setLiveChannelSynced: function (categoryId, streamId, synced, categoryCb) {
        const self = this;
        if (synced && categoryCb && !self.liveCategorySyncs(categoryCb.checked)) {
            const syncingElsewhere = self.liveStreamsSyncingOutside(categoryId);
            categoryCb.checked = !categoryCb.checked;
            self.updateLiveCategoryCounter();
            (self.liveChannelsByCategory[categoryId] || []).forEach(function (channel) {
                if (!syncingElsewhere[channel.StreamId]) {
                    self.updateLiveExclusion(channel.StreamId, true);
                }
            });
        }

        self.updateLiveExclusion(streamId, !synced);
    },

    /**
     * The stream ids that sync through a loaded category other than the given one. Only categories
     * whose channel list has been fetched are known; a stream listed in an unloaded one can still
     * be excluded by a sibling exclusion.
     */
    liveStreamsSyncingOutside: function (categoryId) {
        const self = this;
        const excluded = {};
        self.excludedLiveStreamIds.forEach(function (id) { excluded[id] = true; });
        const syncing = {};
        Object.keys(self.liveChannelsByCategory).forEach(function (key) {
            const otherId = parseInt(key);
            if (otherId === categoryId) return;
            const cb = document.querySelector(
                'input[data-category-type="live"][data-category-id="' + otherId + '"]');
            if (!cb || !self.liveCategorySyncs(cb.checked)) return;
            (self.liveChannelsByCategory[otherId] || []).forEach(function (channel) {
                if (!excluded[channel.StreamId]) {
                    syncing[channel.StreamId] = true;
                }
            });
        });
        return syncing;
    },

    updateLiveExclusion: function (streamId, shouldBeExcluded) {
        const self = this;
        const idx = self.excludedLiveStreamIds.indexOf(streamId);
        if (shouldBeExcluded && idx === -1) {
            self.excludedLiveStreamIds.push(streamId);
        } else if (!shouldBeExcluded && idx !== -1) {
            self.excludedLiveStreamIds.splice(idx, 1);
        }
    },

    // ----- Per-item VOD/Series selection (issue #54), mirroring the Live TV per-channel UI -----

    toggleContentCategory: function (type, categoryId, btn) {
        const self = this;
        const panel = document.querySelector('.content-item-list[data-content-type="' + type + '"][data-cat-id="' + categoryId + '"]');
        if (!panel) return;

        const isExpanded = !!self.expandedContentCategories[type][categoryId];
        if (isExpanded) {
            self.expandedContentCategories[type][categoryId] = false;
            panel.style.display = 'none';
            if (btn) btn.textContent = '▸';
            return;
        }

        self.expandedContentCategories[type][categoryId] = true;
        panel.style.display = '';
        if (btn) btn.textContent = '▾';

        if (self.contentItemsByCategory[type][categoryId]) {
            self.renderContentItems(type, categoryId);
        } else {
            self.fetchContentItemsForCategory(type, categoryId);
        }
    },

    fetchContentItemsForCategory: function (type, categoryId) {
        const self = this;
        const panel = document.querySelector('.content-item-list[data-content-type="' + type + '"][data-cat-id="' + categoryId + '"]');
        if (!panel) return;

        const endpoint = type === 'vod' ? 'XtreamLibrary/Streams/Vod' : 'XtreamLibrary/Series/List';
        const label = type === 'vod' ? 'movies' : 'series';
        const generation = self.categoryLoadGeneration;
        panel.innerHTML = '<div class="fieldDescription" style="padding: 4px 0;">Loading ' + label + '...</div>';

        fetch(ApiClient.getUrl(endpoint) + '?categoryId=' + encodeURIComponent(categoryId) + '&providerIndex=' + self.activeProviderIndex, {
            headers: { 'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken() }
        })
            .then(function (r) {
                if (!r.ok) throw new Error('HTTP ' + r.status);
                return r.json();
            })
            .then(function (items) {
                // Items of the provider shown before must not land in this one's cache.
                if (generation !== self.categoryLoadGeneration) {
                    return;
                }

                self.contentItemsByCategory[type][categoryId] = items || [];
                self.renderContentItems(type, categoryId);
            })
            .catch(function (error) {
                if (generation !== self.categoryLoadGeneration) {
                    return;
                }

                console.error('Failed to load ' + label + ' for category ' + categoryId + ':', error);
                panel.innerHTML = '<div style="color: #d33; padding: 4px 0;">Failed to load ' + label + '. ' +
                    '<button type="button" class="content-item-retry" data-cat-id="' + categoryId + '" data-content-type="' + type + '" ' +
                    'style="background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; padding: 2px 8px; margin-left: 8px; border-radius: 3px;">Retry</button></div>';
                const retry = panel.querySelector('.content-item-retry');
                if (retry) {
                    retry.addEventListener('click', function () {
                        self.fetchContentItemsForCategory(type, categoryId);
                    });
                }
            });
    },

    renderContentItems: function (type, categoryId) {
        const self = this;
        const panel = document.querySelector('.content-item-list[data-content-type="' + type + '"][data-cat-id="' + categoryId + '"]');
        if (!panel) return;

        const items = self.contentItemsByCategory[type][categoryId] || [];
        const label = type === 'vod' ? 'movies' : 'series';
        if (items.length === 0) {
            panel.innerHTML = '<div class="fieldDescription" style="padding: 4px 0;">No ' + label + ' in this category.</div>';
            return;
        }

        const idField = type === 'vod' ? 'StreamId' : 'SeriesId';
        const exclusionList = type === 'vod' ? self.excludedVodStreamIds : self.excludedSeriesIds;
        const excluded = {};
        exclusionList.forEach(function (id) { excluded[id] = true; });

        const categoryCb = document.querySelector('input[data-category-type="' + type + '"][data-category-id="' + categoryId + '"]');
        const categorySelected = categoryCb ? categoryCb.checked : false;

        let html = '';
        html += '<div style="margin: 4px 0;">';
        html += '<button type="button" class="content-item-select-all" data-cat-id="' + categoryId + '" data-content-type="' + type + '" ';
        html += 'style="background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; padding: 2px 8px; border-radius: 3px; margin-right: 6px;">Select all</button>';
        html += '<button type="button" class="content-item-deselect-all" data-cat-id="' + categoryId + '" data-content-type="' + type + '" ';
        html += 'style="background: none; border: 1px solid rgba(255,255,255,0.2); color: inherit; cursor: pointer; padding: 2px 8px; border-radius: 3px;">Deselect all</button>';
        html += '<small style="opacity: 0.6; margin-left: 10px;">' + items.length + ' ' + label + '</small>';
        if (!categorySelected) {
            html += '<small style="opacity: 0.6; margin-left: 10px; font-style: italic;">Category is deselected — tick an item or the category to include it.</small>';
        }
        html += '</div>';

        items.forEach(function (item) {
            const itemId = item[idField];
            const isChecked = categorySelected && !excluded[itemId] ? 'checked' : '';
            html += '<div class="checkboxContainer" style="margin: 2px 0;">';
            html += '<label class="emby-checkbox-label">';
            html += '<input is="emby-checkbox" type="checkbox" class="content-item-cb" ';
            html += 'data-item-id="' + itemId + '" ' + isChecked + '/>';
            html += '<span>' + self.escapeHtml(item.Name || '(unnamed)');
            if (item.Num) {
                html += ' <small style="opacity:0.5;">#' + item.Num + '</small>';
            }
            html += '</span></label></div>';
        });

        panel.innerHTML = html;

        panel.querySelectorAll('.content-item-cb').forEach(function (cb) {
            cb.addEventListener('change', function () {
                const itemId = parseInt(cb.getAttribute('data-item-id'));
                self.updateContentExclusion(type, itemId, !cb.checked);
                // Ticking an item under a deselected category implies the user wants the
                // category included — auto-tick the parent and redraw the panel so the
                // "category deselected" hint clears and sibling items reflect the new state.
                if (cb.checked && categoryCb && !categoryCb.checked) {
                    categoryCb.checked = true;
                    self.renderContentItems(type, categoryId);
                }
            });
        });

        const selectAll = panel.querySelector('.content-item-select-all');
        if (selectAll) {
            selectAll.addEventListener('click', function () {
                if (categoryCb && !categoryCb.checked) {
                    categoryCb.checked = true;
                }
                panel.querySelectorAll('.content-item-cb').forEach(function (cb) {
                    if (!cb.checked) {
                        cb.checked = true;
                        self.updateContentExclusion(type, parseInt(cb.getAttribute('data-item-id')), false);
                    }
                });
            });
        }
        const deselectAll = panel.querySelector('.content-item-deselect-all');
        if (deselectAll) {
            deselectAll.addEventListener('click', function () {
                panel.querySelectorAll('.content-item-cb').forEach(function (cb) {
                    if (cb.checked) {
                        cb.checked = false;
                        self.updateContentExclusion(type, parseInt(cb.getAttribute('data-item-id')), true);
                    }
                });
            });
        }
    },

    updateContentExclusion: function (type, itemId, shouldBeExcluded) {
        const self = this;
        const list = type === 'vod' ? self.excludedVodStreamIds : self.excludedSeriesIds;
        const idx = list.indexOf(itemId);
        if (shouldBeExcluded && idx === -1) {
            list.push(itemId);
        } else if (!shouldBeExcluded && idx !== -1) {
            list.splice(idx, 1);
        }
    },

    getLiveCategoryIdsForSave: function () {
        const self = this;
        // The category checkboxes only exist once the list has been loaded from the provider.
        // Reading them before that returns an empty array, which would quietly rewrite a saved
        // selection to "nothing ticked" - syncing no channels in Custom mode, or every channel
        // in ExcludeSelected mode. Fall back to what was loaded from the config instead.
        const rendered = document.querySelectorAll('input[data-category-type="live"]');
        if (rendered.length === 0) {
            return self.selectedLiveCategoryIds.slice();
        }

        return self.getSelectedCategoryIds('live');
    },

    // The same guard for the Movies and Series lists in Single folder mode. They are only drawn
    // once the provider has answered, so saving while it is unreachable or still loading used to
    // write an empty selection, which the sync reads as "every category".
    getContentCategoryIdsForSave: function (type) {
        const rendered = document.querySelectorAll('input[data-category-type="' + type + '"]');
        if (rendered.length === 0) {
            return (type === 'vod' ? this.selectedVodCategoryIds : this.selectedSeriesCategoryIds).slice();
        }

        return this.getSelectedCategoryIds(type);
    },

    getSelectedCategoryIds: function (type) {
        const checkboxes = document.querySelectorAll('input[data-category-type="' + type + '"]:checked');
        const ids = [];
        checkboxes.forEach(function (checkbox) {
            ids.push(parseInt(checkbox.getAttribute('data-category-id')));
        });
        return ids;
    },

    selectAllCategories: function (type) {
        const self = this;
        const checkboxes = document.querySelectorAll('input[data-category-type="' + type + '"]');
        checkboxes.forEach(function (checkbox) {
            checkbox.checked = true;
        });
        if (type === 'live') {
            // Master "Select all" implies a clean slate: drop any per-channel exclusions so
            // the user gets every channel from every category. Existing expanded panels
            // need redrawing so the channel checkboxes follow the new state.
            //
            // That reasoning is inverted in ExcludeSelected mode, where ticking everything means
            // excluding every category. Per-channel exclusions there are not stale leftovers of a
            // superseded selection, so wiping them would just destroy the user's list.
            self.clearLiveChannelExclusionsIfMeaningless();
            self.redrawExpandedLiveChannelPanels();
            self.updateLiveCategoryCounter();
        } else if (type === 'vod' || type === 'series') {
            // Same clean-slate logic as Live TV: clear per-item exclusions and redraw any
            // expanded panels so the item checkboxes follow the now-selected categories.
            self.clearContentExclusions(type);
        }
    },

    deselectAllCategories: function (type) {
        const self = this;
        const checkboxes = document.querySelectorAll('input[data-category-type="' + type + '"]');
        checkboxes.forEach(function (checkbox) {
            checkbox.checked = false;
        });
        if (type === 'live') {
            // Same clean-slate logic as Select all — the per-channel exclusion list is
            // meaningless when no category is selected, and leaving stale state behind was
            // the root of the "Deselect All seems broken" report.
            //
            // Also inverted in ExcludeSelected mode: unticking everything there means excluding no
            // category, i.e. syncing the lot, and per-channel exclusions are the only filter the
            // user has left. Clearing them would silently undo that.
            self.clearLiveChannelExclusionsIfMeaningless();
            self.redrawExpandedLiveChannelPanels();
            self.updateLiveCategoryCounter();
        } else if (type === 'vod' || type === 'series') {
            self.clearContentExclusions(type);
        }
    },

    clearContentExclusions: function (type) {
        const self = this;
        if (type === 'vod') {
            self.excludedVodStreamIds = [];
        } else {
            self.excludedSeriesIds = [];
        }
        self.redrawExpandedContentItemPanels(type);
    },

    redrawExpandedContentItemPanels: function (type) {
        const self = this;
        const expanded = self.expandedContentCategories[type] || {};
        Object.keys(expanded).forEach(function (categoryId) {
            if (expanded[categoryId] && self.contentItemsByCategory[type][categoryId]) {
                self.renderContentItems(type, parseInt(categoryId));
            }
        });
    },

    clearChannelExclusions: function () {
        const self = this;
        self.excludedLiveStreamIds = [];
        self.redrawExpandedLiveChannelPanels();
        self.updateLiveCategoryCounter();
    },

    redrawExpandedLiveChannelPanels: function () {
        const self = this;
        Object.keys(self.expandedLiveCategories).forEach(function (categoryId) {
            // A panel without a channel list is still loading or shows its Retry button; drawing
            // it now would replace either with "No channels in this category".
            if (self.expandedLiveCategories[categoryId] && self.liveChannelsByCategory[categoryId]) {
                self.renderLiveChannels(parseInt(categoryId));
            }
        });
    },

    getLiveChannelMode: function () {
        const checked = document.querySelector('input[name="LiveChannelMode"]:checked');
        return checked ? checked.value : 'IncludeAll';
    },

    /**
     * Drops the per-channel exclusion list, but only where a bulk category toggle has genuinely
     * made it meaningless - which is Custom mode, where the exclusions only ever qualified a
     * category selection that has just been replaced wholesale. In ExcludeSelected mode they are
     * an independent filter and must survive.
     */
    clearLiveChannelExclusionsIfMeaningless: function () {
        const self = this;
        if (self.getLiveChannelMode() !== 'ExcludeSelected') {
            self.excludedLiveStreamIds = [];
        }
    },

    updateLiveCategoryCounter: function () {
        const counter = document.getElementById('liveCategoryCounter');
        if (!counter) return;
        const all = document.querySelectorAll('input[data-category-type="live"]');
        const checked = document.querySelectorAll('input[data-category-type="live"]:checked');
        // A ticked box means the opposite thing in each mode, so "N of M selected" would read
        // backwards in exclude mode: it is the unticked categories that get synced there.
        if (XtreamLibraryConfig.getLiveChannelMode() === 'ExcludeSelected') {
            counter.textContent = checked.length + ' of ' + all.length + ' categories excluded';
        } else {
            counter.textContent = checked.length + ' of ' + all.length + ' categories selected';
        }
    },

    updateLiveChannelModeVisibility: function () {
        const mode = XtreamLibraryConfig.getLiveChannelMode();
        const customSection = document.getElementById('liveCustomSection');
        if (customSection) {
            customSection.style.display = (mode === 'Custom' || mode === 'ExcludeSelected') ? '' : 'none';
        }

        const hint = document.getElementById('liveChannelModeHint');
        if (hint) {
            if (mode === 'Custom') {
                hint.textContent = 'Only the categories you tick are synced. Tick nothing and nothing syncs.';
            } else if (mode === 'ExcludeSelected') {
                hint.textContent = 'Everything is synced except the categories you tick, so categories your '
                    + 'provider adds later are picked up automatically. Tick nothing and everything syncs.';
            } else {
                hint.textContent = '';
            }
        }

        // A ticked box excludes rather than includes in the new mode, so "Select all" would read as
        // a way to get everything while actually syncing nothing.
        const selectAllLabel = document.getElementById('btnLiveSelectAllLabel');
        const deselectAllLabel = document.getElementById('btnLiveDeselectAllLabel');
        if (selectAllLabel && deselectAllLabel) {
            selectAllLabel.textContent = (mode === 'ExcludeSelected') ? 'Exclude all' : 'Select all';
            deselectAllLabel.textContent = (mode === 'ExcludeSelected') ? 'Exclude none' : 'Deselect all';
        }

        XtreamLibraryConfig.updateLiveCategoryCounter();
    },

    filterLiveCategoryList: function () {
        const input = document.getElementById('liveCategorySearch');
        if (!input) return;
        const query = input.value.trim().toLowerCase();
        const items = document.querySelectorAll('#liveCategoryList .live-cat-row');
        items.forEach(function (item) {
            const name = (item.getAttribute('data-category-name') || '').toLowerCase();
            item.style.display = (query === '' || name.indexOf(query) !== -1) ? '' : 'none';
        });
    },

    // Escapes all five characters, quotes included: the result also goes into quoted attributes
    // (data-category-name, value), and the textContent/innerHTML trick it replaced left quotes
    // alone, so a provider's category name could close the attribute and add an event handler.
    escapeHtml: function (text) {
        return String(text === null || text === undefined ? '' : text)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    },

    updateScheduleVisibility: function () {
        const scheduleType = document.getElementById('selSyncScheduleType').value;
        const intervalSettings = document.getElementById('intervalSettings');
        const dailySettings = document.getElementById('dailySettings');

        if (scheduleType === 'Daily') {
            intervalSettings.style.display = 'none';
            dailySettings.style.display = 'block';
        } else {
            intervalSettings.style.display = 'block';
            dailySettings.style.display = 'none';
        }
    },

    // Hiding only: a switched-off section keeps its values and saves them unchanged.
    updateLiveTvVisibility: function () {
        var on = document.getElementById('chkEnableLiveTv').checked;
        ['liveTvDependentTop', 'liveTvDependentRest'].forEach(function (id) {
            var el = document.getElementById(id);
            if (el) el.style.display = on ? '' : 'none';
        });
    },

    updateCatchupVisibility: function () {
        var el = document.getElementById('catchupDependent');
        if (el) el.style.display = document.getElementById('chkEnableCatchup').checked ? '' : 'none';
    },

    // The tuner choice is EnableNativeTuner shown as two options. Loading only reflects the saved
    // values; nothing changes until the user picks.
    showTunerChoice: function () {
        var native = document.getElementById('chkEnableNativeTuner').checked;
        document.getElementById('radTunerNative').checked = native;
        document.getElementById('radTunerM3u').checked = !native;
        this.updateTunerHint();
    },

    // Picking the M3U tuner turns publishing on, because that tuner reads the published playlist.
    // Picking the native tuner leaves publishing alone: other apps may still use the playlists.
    chooseTuner: function (choice) {
        document.getElementById('chkEnableNativeTuner').checked = choice === 'native';
        if (choice === 'm3u') {
            document.getElementById('chkPublishLiveTvPlaylists').checked = true;
        }
        this.updateTunerHint();
    },

    updateTunerHint: function () {
        var native = document.getElementById('chkEnableNativeTuner').checked;
        var publishing = document.getElementById('chkPublishLiveTvPlaylists').checked;
        var hint = document.getElementById('tunerChoiceHint');
        if (hint) {
            hint.innerHTML = native
                ? 'The plugin lists itself under Dashboard &rarr; Live TV &rarr; Tuner Devices as <strong>Xtream '
                    + 'Library (added by the plugin)</strong>. Do not add a second one by hand, and no M3U tuner '
                    + 'either, or every channel appears twice. This tuner always transcodes, and a channel can take '
                    + 'a few seconds longer to start the first time, because Jellyfin examines the stream first.'
                    + (publishing ? ' <strong>Publish Playlists</strong> is still on, so the playlists with your '
                        + 'password are still served; turn it off under Setup URLs if no other app uses them.' : '')
                : 'Add an <strong>M3U Tuner</strong> (not HDHomeRun) under Dashboard &rarr; Live TV &rarr; Tuner '
                    + 'Devices with the M3U Playlist URL below. It can stream without transcoding, but the '
                    + 'playlist carries your provider password: see Setup URLs.';
        }
        var warning = document.getElementById('tunerChoiceWarning');
        if (warning) {
            var publish = document.getElementById('chkPublishLiveTvPlaylists').checked;
            warning.style.display = (!native && !publish) ? '' : 'none';
        }
        var duplicate = document.getElementById('duplicateTunerWarning');
        if (duplicate) {
            duplicate.style.display = (native && this.m3uTunerOnPluginPlaylist) ? '' : 'none';
        }
    },

    // Asks the server whether Jellyfin also has an M3U tuner reading this plugin's playlist. With
    // the native tuner chosen as well, every channel appears twice. A failed check shows nothing.
    m3uTunerOnPluginPlaylist: false,

    checkDuplicateTuner: function () {
        var self = this;
        // Reset first: the dashboard keeps this object across visits, and a failed check must not
        // leave an earlier answer showing.
        self.m3uTunerOnPluginPlaylist = false;
        self.updateTunerHint();
        fetch(ApiClient.getUrl('XtreamLibrary/LiveTv/TunerCheck'), {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (r) {
            return r.ok ? r.json() : null;
        }).then(function (data) {
            self.m3uTunerOnPluginPlaylist = !!(data && data.M3uTunerOnPluginPlaylist);
            self.updateTunerHint();
        }).catch(function () {
            // Leave the warning hidden; the check is advice, not a requirement.
        });
    },

    hasProvider: function () {
        return this.providers.some(function (p) { return p && p.BaseUrl; });
    },

    updateEmptyState: function () {
        var card = document.getElementById('emptyStateCard');
        if (card) card.style.display = this.hasProvider() ? 'none' : '';
    },

    updateDispatcharrVisibility: function () {
        const enabled = document.getElementById('chkEnableDispatcharrMode').checked;
        document.getElementById('dispatcharrSettings').style.display = enabled ? 'block' : 'none';
    },

    // Language labels only matter for grouped films; hidden otherwise, and kept on save either way.
    updateVersionLanguageVisibility: function () {
        const grouped = document.getElementById('chkGroupMoviesByTmdbId').checked;
        document.getElementById('versionLanguageSettings').style.display = grouped ? '' : 'none';
    },

    updateOrphanSafetyThresholdVisibility: function () {
        const enabled = document.getElementById('chkCleanupOrphans').checked;
        document.getElementById('orphanSafetyThresholdSettings').style.display = enabled ? 'block' : 'none';
    },

    testDispatcharr: function () {
        const self = this;
        const statusSpan = document.getElementById('dispatcharrStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Testing...</span>';

        // GitHub #114. Sent from the form, the way testConnection two sections up already does it.
        // Reading the saved configuration instead meant the obvious order (type, test, save once it
        // goes green) tested the previous password and answered with the same red "authentication
        // failed" that a genuinely wrong one gets, with nothing on screen to tell them apart.
        //
        // An emptied Dispatcharr URL is sent as "" rather than left out: empty asks the server for
        // the Xtream host, and omitting the field asks it for the saved URL. Those differ.
        const credentials = {
            BaseUrl: document.getElementById('txtBaseUrl').value.trim().replace(/\/$/, ''),
            DispatcharrBaseUrl: document.getElementById('txtDispatcharrBaseUrl').value.trim().replace(/\/$/, ''),
            ApiUser: document.getElementById('txtDispatcharrApiUser').value.trim(),
            ApiPass: document.getElementById('txtDispatcharrApiPass').value.trim()
        };

        fetch(ApiClient.getUrl('XtreamLibrary/TestDispatcharr') + '?providerIndex=' + this.activeProviderIndex, {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            },
            body: JSON.stringify(credentials)
        }).then(function (response) {
            return response.json();
        }).then(function (result) {
            // Escaped like its neighbour. The message can carry a server exception, which repeats
            // the URL the user typed.
            if (result.Success) {
                statusSpan.innerHTML = '<span style="color: #52b54b;">' + self.escapeHtml(result.Message) + '</span>';
            } else {
                statusSpan.innerHTML = '<span style="color: #ff6b6b;">' + self.escapeHtml(result.Message) + '</span>';
            }
        }).catch(function (err) {
            statusSpan.innerHTML = '<span style="color: #ff6b6b;">' + self.escapeHtml('Error: ' + err.message) + '</span>';
        });
    },

    clearMetadataCache: function () {
        const statusSpan = document.getElementById('metadataCacheStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Clearing...</span>';

        fetch(ApiClient.getUrl('XtreamLibrary/ClearMetadataCache'), {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json();
        }).then(function (data) {
            if (data.Success) {
                statusSpan.innerHTML = '<span style="color: green;">' + XtreamLibraryConfig.escapeHtml(data.Message) + '</span>';
            } else {
                statusSpan.innerHTML = '<span style="color: red;">Failed to clear cache.</span>';
            }
        }).catch(function (error) {
            console.error('ClearMetadataCache error:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console for details') + '</span>';
        });
    },

    // Counts for the genre rewrite: one sentence about the NFO files, one about the items in
    // Jellyfin. Reasons come from the server's enum names.
    genreRewriteSummary: function (data) {
        var parts = [
            (data.DryRun ? 'Dry run: ' : '') + 'scanned ' + (data.Scanned || 0),
            (data.DryRun ? 'would change ' : 'changed ') + (data.Changed || 0),
            'unchanged ' + (data.Unchanged || 0)
        ];
        var skipped = data.Skipped || {};
        Object.keys(skipped).sort().forEach(function (reason) {
            parts.push('skipped (' + reason.replace(/^Skipped/, '') + ') ' + skipped[reason]);
        });
        if (data.StoppedAtLimit) {
            parts.push('stopped at the limit');
        }
        if (data.StoppedForSync) {
            parts.push('stopped because a sync started');
        }
        var folders = data.FolderProblems || {};
        Object.keys(folders).sort().forEach(function (reason) {
            parts.push('folders not walked (' + reason + ') ' + folders[reason]);
        });
        if (data.StoppedForScan) {
            parts.push('stopped because a library scan started');
        }
        var items = [(data.DryRun ? 'would change ' : 'changed ') + (data.ItemsChanged || 0)];
        if (data.VersionsChanged) {
            items.push((data.DryRun ? 'would change ' : 'changed ') + data.VersionsChanged + ' other movie version(s)');
        }
        var left = data.ItemsLeft || {};
        Object.keys(left).sort().forEach(function (reason) {
            items.push('left alone (' + (XtreamLibraryConfig.genreItemReasons[reason] || reason) + ') ' + left[reason]);
        });
        if (data.VersionsLeft) {
            items.push('left alone (other movie versions: locked, other genres, or an NFO that is newer or whose date cannot be read) ' + data.VersionsLeft);
        }
        // Not "left alone": nothing had to change for these.
        var noChange = data.ItemsNoChangeNeeded || {};
        Object.keys(noChange).sort().forEach(function (reason) {
            items.push('no change needed (' + (XtreamLibraryConfig.genreItemReasons[reason] || reason) + ') ' + noChange[reason]);
        });
        if (data.ItemFailures) {
            items.push('FAILED ' + data.ItemFailures);
        }
        return 'NFO files: ' + parts.join(', ') + '. Items in Jellyfin: ' + items.join(', ') + '.';
    },

    genreItemReasons: {
        AlreadyRight: 'already has the genres',
        Locked: 'locked in Jellyfin',
        WebImage: 'Jellyfin has not stored an image of it yet',
        WaitingForScan: 'NFO is newer, the next library scan reads it',
        OtherGenres: 'has other genres, maybe edited by hand',
        LeftToProviders: 'genres left to Jellyfin',
        NotInJellyfin: 'not in Jellyfin yet',
        NfoNotRead: 'Jellyfin does not read this NFO'
    },

    // Whether something went wrong, so the result is not shown as a success.
    genreRewriteFailed: function (data) {
        return (data.ItemFailures || 0) > 0
            || ((data.Skipped || {}).SkippedIoError || 0) > 0
            || ((data.FolderProblems || {}).Unreadable || 0) > 0;
    },

    // The result as HTML: the counts, an error when something failed, and the first file names.
    genreRewriteHtml: function (data) {
        var failed = XtreamLibraryConfig.genreRewriteFailed(data);
        // A missing folder is normal for a library with only movies or only series, but it can
        // also be a share that is not mounted, so it is no success either.
        var partial = Object.keys(data.FolderProblems || {}).length > 0;
        var webImages = ((data.ItemsLeft || {}).WebImage || 0) > 0;
        var html = '<span style="color: ' + (failed ? 'red' : partial || webImages ? 'orange' : 'green') + ';">'
            + (failed ? 'Not everything worked. Look in the Jellyfin log, then run it again.<br>' : '')
            + (partial ? 'Not all library folders were looked at.<br>' : '')
            + (webImages ? 'Some items were left alone with their NFO, because Jellyfin has not stored an image of them yet.<br>' : '')
            + XtreamLibraryConfig.escapeHtml(XtreamLibraryConfig.genreRewriteSummary(data)) + '</span>';
        [
            ['Failed in Jellyfin:', data.FailedFiles],
            ['Item left alone because it has other genres; to change them, edit them in Jellyfin:', data.OtherGenresFiles],
            [data.DryRun ? 'NFO files that would change:' : 'Changed NFO files:', data.ChangedFiles]
        ].forEach(function (list) {
            if ((list[1] || []).length > 0) {
                html += '<br><br>' + list[0] + '<br>' + list[1].map(XtreamLibraryConfig.escapeHtml).join('<br>');
            }
        });
        return html;
    },

    // A whole number of files, 0 meaning no limit; null for anything else (empty, negative,
    // fractional, text).
    parseGenreRewriteLimit: function (value) {
        var text = String(value === undefined || value === null ? '' : value).trim();
        return /^[0-9]+$/.test(text) ? parseInt(text, 10) : null;
    },

    rewriteGenres: function () {
        var statusSpan = document.getElementById('genreRewriteStatus');
        var dryRun = document.getElementById('chkGenreRewriteDryRun').checked;
        var limit = XtreamLibraryConfig.parseGenreRewriteLimit(document.getElementById('txtGenreRewriteLimit').value);
        if (limit === null) {
            // Never fall back to "no limit": a trial with a mistyped limit would rewrite everything.
            statusSpan.innerHTML = '<span style="color: red;">Enter a whole number, or 0 for no limit.</span>';
            return;
        }
        var scope = document.getElementById('selGenreRewriteScope').value || 'All';
        if (!dryRun && !window.confirm('Rewrite the genres of existing NFO files and their items in Jellyfin with the saved genre settings? There is no undo.'
            + (limit > 0 ? ' At most ' + limit + (limit === 1 ? ' movie or series is changed.' : ' movies and series are changed.') : ''))) {
            return;
        }
        statusSpan.innerHTML = '<span style="color: orange;">Working...</span>';
        var query = 'dryRun=' + dryRun + '&limit=' + limit + '&scope=' + encodeURIComponent(scope);
        fetch(ApiClient.getUrl('XtreamLibrary/RewriteGenres') + '?' + query, {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json().then(function (data) {
                return { ok: response.ok, data: data };
            });
        }).then(function (r) {
            if (r.ok) {
                statusSpan.innerHTML = XtreamLibraryConfig.genreRewriteHtml(r.data);
            } else {
                statusSpan.innerHTML = '<span style="color: red;">'
                    + XtreamLibraryConfig.escapeHtml((r.data && r.data.Message) || 'Failed.') + '</span>';
            }
        }).catch(function (error) {
            console.error('RewriteGenres error:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console for details') + '</span>';
        });
    },

    // Built from the saved provider, because that is what the server deletes: the folder under
    // the saved LibraryPath. The form may hold an edit that has not been saved yet.
    cleanConfirmMessage: function (folder, saved) {
        var name = (saved.Name || '').trim() || ('Provider ' + (this.activeProviderIndex + 1));
        var root = (saved.LibraryPath || '').trim().replace(/\/$/, '');
        var message = 'Delete every ' + (folder === 'Movies' ? 'movie' : 'series') + ' file of "' + name + '" in '
            + root + '/' + folder + '?\n\n'
            + 'The next sync writes them again, but Jellyfin sees them as new items: watched status, '
            + 'favourites and resume points are lost. This cannot be undone.';
        var formRoot = document.getElementById('txtLibraryPath').value.trim().replace(/\/$/, '');
        if (formRoot !== root) {
            message += '\n\nThe Library Path field has a change that is not saved. This deletes the saved '
                + 'folder named above, not ' + formRoot + '/' + folder + '.';
        }
        return message;
    },

    confirmAndClean: function (folder, endpoint) {
        var self = this;
        ApiClient.getPluginConfiguration(this.pluginUniqueId).then(function (config) {
            var saved = (config.Providers || [])[self.activeProviderIndex];
            if (!saved) {
                Dashboard.alert('This provider has not been saved yet, so there is nothing to delete.');
                return;
            }
            if (confirm(self.cleanConfirmMessage(folder, saved))) {
                self.cleanLibraryFolder(endpoint);
            }
        });
    },

    cleanMovies: function () {
        this.confirmAndClean('Movies', 'CleanMovies');
    },

    cleanSeries: function () {
        this.confirmAndClean('Series', 'CleanSeries');
    },

    cleanLibraryFolder: function (endpoint) {
        const statusDiv = document.getElementById('cleanLibrariesStatus');
        statusDiv.innerHTML = '<span style="color: orange;">Deleting...</span>';

        fetch(ApiClient.getUrl('XtreamLibrary/' + endpoint) + '?providerIndex=' + XtreamLibraryConfig.activeProviderIndex, {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json();
        }).then(function (data) {
            if (data.Success) {
                statusDiv.innerHTML = '<span style="color: green;">' + XtreamLibraryConfig.escapeHtml(data.Message) + '</span>';
            } else {
                statusDiv.innerHTML = '<span style="color: red;">' + XtreamLibraryConfig.escapeHtml(data.Message || 'Failed to clean library.') + '</span>';
            }
        }).catch(function (error) {
            console.error('Clean library error:', error);
            statusDiv.innerHTML = '<span style="color: red;">Failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console for details') + '</span>';
        });
    },

    // Live TV functions
    loadLiveCategories: function () {
        const statusSpan = document.getElementById('liveCategoryLoadStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Loading...</span>';
        const self = this;

        fetch(ApiClient.getUrl('XtreamLibrary/Categories/Live'), {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (r) {
            return r.ok ? r.json() : Promise.reject(r);
        }).then(function (categories) {
            self.liveCategories = categories || [];
            self.renderCategoryList('live', self.liveCategories, self.selectedLiveCategoryIds);
            document.getElementById('liveSingleFolderSection').style.display = 'block';
            statusSpan.innerHTML = '<span style="color: green;">Loaded ' + self.liveCategories.length + ' categories</span>';
        }).catch(function (error) {
            console.error('Failed to load Live TV categories:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed to load. Check credentials.</span>';
        });
    },

    updateLiveTvUrls: function () {
        var baseUrl = window.location.origin;
        document.getElementById('txtM3UUrl').value = baseUrl + '/XtreamLibrary/LiveTv.m3u';
        document.getElementById('txtEpgUrl').value = baseUrl + '/XtreamLibrary/Epg.xml';
        document.getElementById('txtCatchupUrl').value = baseUrl + '/XtreamLibrary/Catchup.m3u';
    },

    copyToClipboard: function (elementId) {
        var input = document.getElementById(elementId);
        input.select();
        input.setSelectionRange(0, 99999);
        navigator.clipboard.writeText(input.value).then(function () {
            // Brief visual feedback
            var originalBg = input.style.background;
            input.style.background = 'rgba(0, 200, 0, 0.3)';
            setTimeout(function () {
                input.style.background = originalBg;
            }, 500);
        }).catch(function (err) {
            console.error('Failed to copy:', err);
        });
    },

    // Dashboard methods
    loadDashboard: function () {
        var self = this;
        fetch(ApiClient.getUrl('XtreamLibrary/Dashboard'), {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (r) {
            return r.ok ? r.json() : null;
        }).then(function (data) {
            if (!data) return;
            self.renderDashboardStatus(data.LastSync, data.Progress);
            self.renderDashboardSchedule(data);
            self.renderLibraryStats(data.LibraryStats);
            self.renderDashboardHistory(data.History);

            if (data.Progress && data.Progress.IsRunning) {
                self.showDashboardProgress(data.Progress);
                self.startDashboardProgressPolling();
                self.updateDashboardSyncButton(true);
            } else {
                self.hideDashboardProgress();
                self.stopDashboardProgressPolling();
                self.updateDashboardSyncButton(false);
            }

            // Show/hide retry button
            var btnRetry = document.getElementById('btnDashboardRetry');
            var failedCount = document.getElementById('dashboardFailedCount');
            if (btnRetry && data.LastSync && data.LastSync.FailedItems && data.LastSync.FailedItems.length > 0) {
                btnRetry.style.display = 'inline-block';
                if (failedCount) failedCount.textContent = data.LastSync.FailedItems.length;
            } else if (btnRetry) {
                btnRetry.style.display = 'none';
            }
        }).catch(function (err) {
            console.error('Dashboard load error:', err);
        });
    },

    renderDashboardStatus: function (lastSync, progress) {
        var container = document.getElementById('dashboardSyncStatus');
        if (!container) return;

        if (!lastSync) {
            container.innerHTML = '<span style="opacity: 0.5;">No sync has been performed yet.</span>';
            return;
        }

        var orphanSkip = this.orphanSkipSummary(lastSync);

        var statusBadge;
        if (!lastSync.Success) {
            statusBadge = '<span class="status-badge status-badge-failed">Failed</span>';
        } else if (orphanSkip) {
            statusBadge = '<span class="status-badge status-badge-warning">Warnings</span>';
        } else {
            statusBadge = '<span class="status-badge status-badge-success">Success</span>';
        }

        var typeBadge = lastSync.WasIncrementalSync
            ? '<span class="status-badge status-badge-incremental">Incremental</span>'
            : '<span class="status-badge status-badge-full">Full Sync</span>';

        if (progress && progress.IsRunning) {
            statusBadge = '<span class="status-badge status-badge-running">Running</span>';
        }

        var duration = this.formatDuration(lastSync.StartTime, lastSync.EndTime);
        var time = new Date(lastSync.StartTime).toLocaleString();

        var html = '<div style="margin-bottom: 10px;">' + statusBadge + ' ' + typeBadge + '</div>';
        html += '<div style="opacity: 0.7; margin-bottom: 10px;">' + time + ' &middot; ' + duration + '</div>';

        // Stat counters
        html += '<div>';
        html += this.renderStatBadge(lastSync.TotalMovies || (lastSync.MoviesCreated + lastSync.MoviesSkipped), 'Movies');
        html += this.renderStatBadge(lastSync.TotalSeries || (lastSync.SeriesCreated + (lastSync.SeriesSkipped || 0)), 'Series');
        html += this.renderStatBadge(lastSync.TotalEpisodes || (lastSync.EpisodesCreated + lastSync.EpisodesSkipped), 'Episodes');
        html += this.renderStatBadge(lastSync.MoviesCreated + (lastSync.SeriesCreated || 0) + lastSync.EpisodesCreated, 'Created');
        if (lastSync.Errors > 0) {
            html += '<div class="dashboard-stat" style="border: 1px solid rgba(255,100,100,0.3);">';
            html += '<span class="stat-value" style="color: #e08282;">' + lastSync.Errors + '</span>';
            html += '<span class="stat-label">Errors</span></div>';
        }
        if (orphanSkip) {
            html += '<div class="dashboard-stat" style="border: 1px solid rgba(224,200,130,0.35);">';
            html += '<span class="stat-value" style="color: #e0c882;">' + orphanSkip.total.toLocaleString() + '</span>';
            html += '<span class="stat-label">Cleanup skipped</span></div>';
        }
        html += '</div>';

        if (orphanSkip) {
            html += '<div class="sync-warning-panel">';
            html += '<div class="sync-warning-title">' + orphanSkip.total.toLocaleString() + ' orphaned files were not deleted</div>';
            html += '<div class="sync-warning-detail">';
            html += (orphanSkip.ratioPct !== null ? orphanSkip.ratioPct + '% of the library ' : 'The deletion ratio ');
            html += 'exceeds the ' + orphanSkip.thresholdPct + '% safety limit, so cleanup was blocked. See Last Sync details below.';
            html += '</div></div>';
        }

        container.innerHTML = html;
    },

    renderStatBadge: function (value, label) {
        return '<div class="dashboard-stat"><span class="stat-value">' + (value || 0) + '</span><span class="stat-label">' + label + '</span></div>';
    },

    renderDashboardSchedule: function (data) {
        var container = document.getElementById('dashboardSchedule');
        if (!container) return;

        var html = '<div style="margin-bottom: 8px;"><strong>Type:</strong> ' + this.escapeHtml(data.ScheduleType) + '</div>';
        if (data.NextSyncTime) {
            html += '<div><strong>Next sync:</strong> ' + this.escapeHtml(data.NextSyncDisplay);
            html += '<br/><span style="opacity: 0.5; font-size: 0.9em;">' + new Date(data.NextSyncTime).toLocaleString() + '</span></div>';
        } else {
            html += '<div style="opacity: 0.5;">Next sync time unavailable (no previous sync)</div>';
        }

        container.innerHTML = html;
    },

    renderLibraryStats: function (stats) {
        var container = document.getElementById('dashboardLibraryStats');
        if (!container) return;

        if (!stats || (stats.TotalMovieFolders === 0 && stats.TotalSeriesFolders === 0)) {
            container.innerHTML = '<span style="opacity: 0.5;">No library content found. Run a sync first.</span>';
            return;
        }

        var html = '';

        if (stats.TotalMovieFolders > 0) {
            var moviePct = Math.round((stats.MatchedMovies / stats.TotalMovieFolders) * 100);
            html += '<div class="library-stat-bar">';
            html += '<span style="width: 80px;">Movies</span>';
            html += '<div class="bar-container"><div class="bar-fill" style="width: ' + moviePct + '%;"></div></div>';
            html += '<span style="width: 120px; text-align: right;">' + stats.MatchedMovies + ' / ' + stats.TotalMovieFolders + ' (' + moviePct + '%)</span>';
            html += '</div>';
            if (stats.UnmatchedMovies > 0) {
                html += '<div style="opacity: 0.5; font-size: 0.85em; margin-left: 80px;">' + stats.UnmatchedMovies + ' unmatched</div>';
            }
        }

        if (stats.TotalSeriesFolders > 0) {
            var seriesPct = Math.round((stats.MatchedSeries / stats.TotalSeriesFolders) * 100);
            html += '<div class="library-stat-bar" style="margin-top: 8px;">';
            html += '<span style="width: 80px;">Series</span>';
            html += '<div class="bar-container"><div class="bar-fill" style="width: ' + seriesPct + '%;"></div></div>';
            html += '<span style="width: 120px; text-align: right;">' + stats.MatchedSeries + ' / ' + stats.TotalSeriesFolders + ' (' + seriesPct + '%)</span>';
            html += '</div>';
            if (stats.UnmatchedSeries > 0) {
                html += '<div style="opacity: 0.5; font-size: 0.85em; margin-left: 80px;">' + stats.UnmatchedSeries + ' unmatched</div>';
            }
        }

        container.innerHTML = html;
    },

    renderDashboardHistory: function (history) {
        var container = document.getElementById('dashboardHistory');
        if (!container) return;

        if (!history || history.length === 0) {
            container.innerHTML = '<span style="opacity: 0.5;">No sync history yet.</span>';
            return;
        }

        var self = this;
        var html = '<table class="dashboard-history-table">';
        html += '<thead><tr><th>Time</th><th>Status</th><th>Type</th><th>Duration</th><th></th><th>Added</th><th>Deleted</th><th>Errors</th></tr></thead>';
        html += '<tbody>';

        var colorNum = function (val, color) {
            return val > 0 ? '<span style="color: ' + color + ';">' + val + '</span>' : '0';
        };

        history.forEach(function (entry) {
            var time = new Date(entry.StartTime).toLocaleString();
            var entrySkip = self.orphanSkipSummary(entry);
            var statusBadge;
            if (!entry.Success) {
                statusBadge = '<span class="status-badge status-badge-failed">Fail</span>';
            } else if (entrySkip) {
                statusBadge = '<span class="status-badge status-badge-warning" title="Skipped cleanup of '
                    + entrySkip.total.toLocaleString() + ' orphaned files">Warn</span>';
            } else {
                statusBadge = '<span class="status-badge status-badge-success">OK</span>';
            }

            var typeBadge = entry.WasIncrementalSync ? 'Incr' : 'Full';
            var duration = self.formatDuration(entry.StartTime, entry.EndTime);
            var errors = entry.Errors || 0;

            // Movies row
            html += '<tr>';
            html += '<td rowspan="2" style="white-space: nowrap; vertical-align: middle;">' + time + '</td>';
            html += '<td rowspan="2" style="vertical-align: middle;">' + statusBadge + '</td>';
            html += '<td rowspan="2" style="vertical-align: middle;">' + typeBadge + '</td>';
            html += '<td rowspan="2" style="vertical-align: middle;">' + duration + '</td>';
            html += '<td style="opacity: 0.6; font-size: 0.85em;">Movies</td>';
            html += '<td>' + colorNum(entry.MoviesCreated || 0, '#82e0aa') + '</td>';
            html += '<td>' + colorNum(entry.MoviesDeleted || 0, '#e0c882') + '</td>';
            html += '<td rowspan="2" style="vertical-align: middle;">' + colorNum(errors, '#e08282') + '</td>';
            html += '</tr>';

            // Series row
            html += '<tr>';
            html += '<td style="opacity: 0.6; font-size: 0.85em;">Series</td>';
            html += '<td>' + colorNum((entry.SeriesCreated || 0) + (entry.EpisodesCreated || 0), '#82e0aa') + '</td>';
            html += '<td>' + colorNum((entry.SeriesDeleted || 0) + (entry.EpisodesDeleted || 0), '#e0c882') + '</td>';
            html += '</tr>';
        });

        html += '</tbody></table>';
        container.innerHTML = html;
    },

    showDashboardProgress: function (progress) {
        var section = document.getElementById('dashboardProgressSection');
        var content = document.getElementById('dashboardProgressContent');
        if (!section || !content) return;

        section.style.display = 'block';

        var percentage = 0;
        if (progress.TotalItems > 0) {
            percentage = Math.round((progress.ItemsProcessed / progress.TotalItems) * 100);
        }

        var html = '';

        // Phase text
        var phase = '';
        if (progress.MoviePhase || progress.SeriesPhase) {
            if (progress.MoviePhase) phase += progress.MoviePhase;
            if (progress.SeriesPhase) {
                if (progress.MoviePhase) phase += ' | ';
                phase += progress.SeriesPhase;
            }
        } else {
            phase = progress.Phase || '';
        }
        html += '<div style="margin-bottom: 6px;">' + this.escapeHtml(phase) + '</div>';

        // Progress bar
        html += '<div class="dashboard-progress-bar"><div class="dashboard-progress-fill" style="width: ' + percentage + '%;"></div></div>';

        // Details
        var details = [];
        if (progress.TotalCategories > 0) {
            details.push('Batches: ' + progress.CategoriesProcessed + '/' + progress.TotalCategories);
        }
        if (progress.TotalItems > 0) {
            details.push('Items: ' + progress.ItemsProcessed + '/' + progress.TotalItems + ' (' + percentage + '%)');
        }
        if (progress.CurrentItem) {
            details.push(this.escapeHtml(progress.CurrentItem));
        }
        if (details.length > 0) {
            html += '<div style="opacity: 0.7; font-size: 0.9em;">' + details.join(' &middot; ') + '</div>';
        }

        // Live counters
        var counters = [];
        if (progress.MoviesCreated > 0) counters.push(progress.MoviesCreated + ' movies created');
        if ((progress.MoviesUpdated || 0) > 0) counters.push(progress.MoviesUpdated + ' movies updated');
        if (progress.EpisodesCreated > 0) counters.push(progress.EpisodesCreated + ' episodes created');
        if ((progress.EpisodesUpdated || 0) > 0) counters.push(progress.EpisodesUpdated + ' episodes updated');
        if (counters.length > 0) {
            html += '<div style="margin-top: 6px; color: #82e0aa; font-size: 0.9em;">' + counters.join(' &middot; ') + '</div>';
        }

        content.innerHTML = html;
    },

    hideDashboardProgress: function () {
        var section = document.getElementById('dashboardProgressSection');
        if (section) section.style.display = 'none';
    },

    startDashboardProgressPolling: function () {
        var self = this;
        self.stopDashboardProgressPolling();

        self.dashboardProgressInterval = setInterval(function () {
            fetch(ApiClient.getUrl('XtreamLibrary/Progress'), {
                method: 'GET',
                headers: {
                    'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
                }
            }).then(function (r) {
                return r.ok ? r.json() : null;
            }).then(function (progress) {
                if (progress && progress.IsRunning) {
                    self.showDashboardProgress(progress);
                } else {
                    // Sync finished
                    self.hideDashboardProgress();
                    self.stopDashboardProgressPolling();
                    self.updateDashboardSyncButton(false);
                    var actionSpan = document.getElementById('dashboardSyncAction');
                    if (actionSpan) actionSpan.innerHTML = '';
                    self.loadDashboard();
                }
            }).catch(function () {});
        }, 500);
    },

    stopDashboardProgressPolling: function () {
        if (this.dashboardProgressInterval) {
            clearInterval(this.dashboardProgressInterval);
            this.dashboardProgressInterval = null;
        }
    },

    updateDashboardSyncButton: function (isRunning) {
        var btn = document.getElementById('btnDashboardSync');
        if (!btn) return;
        if (isRunning) {
            btn.querySelector('span').textContent = 'Cancel Sync';
            btn.style.background = '#c0392b';
        } else {
            btn.querySelector('span').textContent = 'Run Sync Now';
            btn.style.background = '';
        }
    },

    dashboardSync: function () {
        var self = this;
        var actionSpan = document.getElementById('dashboardSyncAction');

        // Check if sync is running (button shows "Cancel")
        var btn = document.getElementById('btnDashboardSync');
        if (btn && btn.querySelector('span').textContent === 'Cancel Sync') {
            if (actionSpan) actionSpan.innerHTML = '<span style="color: orange;">Cancelling...</span>';
            fetch(ApiClient.getUrl('XtreamLibrary/Cancel'), {
                method: 'POST',
                headers: { 'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken() }
            }).then(function () {
                // The polling will detect completion
            }).catch(function () {});
            return;
        }

        if (actionSpan) actionSpan.innerHTML = '<span style="color: orange;">Starting sync...</span>';
        self.updateDashboardSyncButton(true);

        fetch(ApiClient.getUrl('XtreamLibrary/Sync'), {
            method: 'POST',
            headers: { 'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken() }
        }).then(function (r) { return r.json(); }).then(function (data) {
            if (data.Success || (data.Message && data.Message.includes('already in progress'))) {
                if (actionSpan) actionSpan.innerHTML = '<span style="color: orange;">Sync in progress...</span>';
                self.startDashboardProgressPolling();
                // Also update the General tab sync button state
                self.isSyncing = true;
                var syncBtn = document.getElementById('btnManualSync');
                if (syncBtn) {
                    syncBtn.querySelector('span').textContent = 'Cancel Sync';
                    syncBtn.style.background = '#c0392b';
                }
                self.startProgressPolling();
                self.pollForCompletion();
            } else {
                self.updateDashboardSyncButton(false);
                if (actionSpan) actionSpan.innerHTML = '<span style="color: red;">' + XtreamLibraryConfig.escapeHtml(data.Message || 'Failed') + '</span>';
            }
        }).catch(function (err) {
            self.updateDashboardSyncButton(false);
            if (actionSpan) actionSpan.innerHTML = '<span style="color: red;">Failed: ' + XtreamLibraryConfig.escapeHtml(err.message || 'Error') + '</span>';
        });
    },

    dashboardRetryFailed: function () {
        var self = this;
        var actionSpan = document.getElementById('dashboardSyncAction');
        if (actionSpan) actionSpan.innerHTML = '<span style="color: orange;">Retrying failed items...</span>';

        fetch(ApiClient.getUrl('XtreamLibrary/RetryFailed'), {
            method: 'POST',
            headers: { 'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken() }
        }).then(function (r) { return r.json(); }).then(function (data) {
            if (data.Success || (data.Message && data.Message.includes('already in progress'))) {
                if (actionSpan) actionSpan.innerHTML = '<span style="color: orange;">Retrying failed items: sync in progress...</span>';
                self.startDashboardProgressPolling();
                self.startProgressPolling();
                self.pollForCompletion();
            } else {
                if (actionSpan) actionSpan.innerHTML = '<span style="color: red;">Retry failed: ' + XtreamLibraryConfig.escapeHtml(data.Message || data.Error || 'Unknown') + '</span>';
            }
        }).catch(function (err) {
            if (actionSpan) actionSpan.innerHTML = '<span style="color: red;">Retry failed: ' + XtreamLibraryConfig.escapeHtml(err.message || 'Error') + '</span>';
        });
    },

    downloadLog: function () {
        var statusSpan = document.getElementById('downloadLogStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Preparing...</span>';

        fetch(ApiClient.getUrl('XtreamLibrary/DownloadLog'), {
            method: 'GET',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            if (!response.ok) {
                throw new Error('HTTP ' + response.status);
            }
            return response.blob();
        }).then(function (blob) {
            var url = URL.createObjectURL(blob);
            var a = document.createElement('a');
            a.href = url;
            a.download = 'xtream-library-log.txt';
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            URL.revokeObjectURL(url);
            statusSpan.innerHTML = '<span style="color: green;">Downloaded!</span>';
        }).catch(function (error) {
            console.error('DownloadLog error:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console') + '</span>';
        });
    },

    refreshLiveTvCache: function () {
        const statusSpan = document.getElementById('liveTvCacheStatus');
        statusSpan.innerHTML = '<span style="color: orange;">Refreshing...</span>';

        fetch(ApiClient.getUrl('XtreamLibrary/LiveTv/RefreshCache'), {
            method: 'POST',
            headers: {
                'Authorization': 'MediaBrowser Token=' + ApiClient.accessToken()
            }
        }).then(function (response) {
            return response.json();
        }).then(function (data) {
            if (data.Success) {
                statusSpan.innerHTML = '<span style="color: green;">' + XtreamLibraryConfig.escapeHtml(data.Message) + '</span>';
            } else {
                statusSpan.innerHTML = '<span style="color: red;">Failed to refresh cache.</span>';
            }
        }).catch(function (error) {
            console.error('RefreshLiveTvCache error:', error);
            statusSpan.innerHTML = '<span style="color: red;">Failed: ' + XtreamLibraryConfig.escapeHtml(error.message || 'Check console for details') + '</span>';
        });
    }
    };

    if (typeof globalThis !== 'undefined') {
        globalThis.XtreamLibraryConfig = obj;
    }
    return obj;
})();

// Initialize when DOM is ready
function initXtreamLibraryConfig() {
    const form = document.getElementById('XtreamLibraryConfigForm');
    const btnTest = document.getElementById('btnTestConnection');
    const btnSync = document.getElementById('btnManualSync');
    const btnLoadVodCategories = document.getElementById('btnLoadVodCategories');
    const btnLoadSeriesCategories = document.getElementById('btnLoadSeriesCategories');

    // Tab switching
    document.querySelectorAll('.xtream-tab').forEach(function (tab) {
        tab.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.switchTab(tab.getAttribute('data-tab'));
        });
    });

    if (form) {
        form.addEventListener('submit', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.saveConfig();
            return false;
        });
    }

    if (btnTest) {
        btnTest.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.testConnection();
        });
    }

    if (btnSync) {
        btnSync.addEventListener('click', function (e) {
            e.preventDefault();
            if (XtreamLibraryConfig.isSyncing) {
                XtreamLibraryConfig.cancelSync();
            } else {
                XtreamLibraryConfig.runSync();
            }
        });
    }

    const btnRetryFailed = document.getElementById('btnRetryFailed');
    if (btnRetryFailed) {
        btnRetryFailed.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.retryFailed();
        });
    }

    var btnDashboardSync = document.getElementById('btnDashboardSync');
    if (btnDashboardSync) {
        btnDashboardSync.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.dashboardSync();
        });
    }

    var btnDashboardRetry = document.getElementById('btnDashboardRetry');
    if (btnDashboardRetry) {
        btnDashboardRetry.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.dashboardRetryFailed();
        });
    }

    if (btnLoadVodCategories) {
        btnLoadVodCategories.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.loadVodCategories();
        });
    }

    if (btnLoadSeriesCategories) {
        btnLoadSeriesCategories.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.loadSeriesCategories();
        });
    }


    var chkEnableDispatcharrMode = document.getElementById('chkEnableDispatcharrMode');
    if (chkEnableDispatcharrMode) {
        chkEnableDispatcharrMode.addEventListener('change', function () {
            XtreamLibraryConfig.updateDispatcharrVisibility();
        });
    }

    var chkGroupMoviesByTmdbId = document.getElementById('chkGroupMoviesByTmdbId');
    if (chkGroupMoviesByTmdbId) {
        chkGroupMoviesByTmdbId.addEventListener('change', function () {
            XtreamLibraryConfig.updateVersionLanguageVisibility();
        });
    }

    var chkEnableLiveTv = document.getElementById('chkEnableLiveTv');
    if (chkEnableLiveTv) {
        chkEnableLiveTv.addEventListener('change', function () {
            XtreamLibraryConfig.updateLiveTvVisibility();
        });
    }

    var chkEnableCatchup = document.getElementById('chkEnableCatchup');
    if (chkEnableCatchup) {
        chkEnableCatchup.addEventListener('change', function () {
            XtreamLibraryConfig.updateCatchupVisibility();
        });
    }

    ['radTunerNative', 'radTunerM3u'].forEach(function (id) {
        var radio = document.getElementById(id);
        if (radio) {
            radio.addEventListener('change', function () {
                if (radio.checked) XtreamLibraryConfig.chooseTuner(radio.value);
            });
        }
    });

    var chkPublishLiveTvPlaylists = document.getElementById('chkPublishLiveTvPlaylists');
    if (chkPublishLiveTvPlaylists) {
        chkPublishLiveTvPlaylists.addEventListener('change', function () {
            XtreamLibraryConfig.updateTunerHint();
        });
    }

    var btnGoToProvider = document.getElementById('btnGoToProvider');
    if (btnGoToProvider) {
        btnGoToProvider.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.switchTab('provider');
        });
    }

    var chkCleanupOrphans = document.getElementById('chkCleanupOrphans');
    if (chkCleanupOrphans) {
        chkCleanupOrphans.addEventListener('change', function () {
            XtreamLibraryConfig.updateOrphanSafetyThresholdVisibility();
        });
    }

    var btnTestDispatcharr = document.getElementById('btnTestDispatcharr');
    if (btnTestDispatcharr) {
        btnTestDispatcharr.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.testDispatcharr();
        });
    }

    var btnClearMetadataCache = document.getElementById('btnClearMetadataCache');
    if (btnClearMetadataCache) {
        btnClearMetadataCache.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.clearMetadataCache();
        });
    }

    var btnRewriteGenres = document.getElementById('btnRewriteGenres');
    if (btnRewriteGenres) {
        btnRewriteGenres.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.rewriteGenres();
        });
    }

    var btnCleanMovies = document.getElementById('btnCleanMovies');
    if (btnCleanMovies) {
        btnCleanMovies.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.cleanMovies();
        });
    }

    var btnCleanSeries = document.getElementById('btnCleanSeries');
    if (btnCleanSeries) {
        btnCleanSeries.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.cleanSeries();
        });
    }

    var btnDownloadLog = document.getElementById('btnDownloadLog');
    if (btnDownloadLog) {
        btnDownloadLog.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.downloadLog();
        });
    }

    var selSyncScheduleType = document.getElementById('selSyncScheduleType');
    if (selSyncScheduleType) {
        selSyncScheduleType.addEventListener('change', function () {
            XtreamLibraryConfig.updateScheduleVisibility();
        });
    }

    // Folder mode change handlers
    var selMovieFolderMode = document.getElementById('selMovieFolderMode');
    if (selMovieFolderMode) {
        selMovieFolderMode.addEventListener('change', function () {
            XtreamLibraryConfig.updateFolderModeVisibility('vod', true);
        });
    }

    var selSeriesFolderMode = document.getElementById('selSeriesFolderMode');
    if (selSeriesFolderMode) {
        selSeriesFolderMode.addEventListener('change', function () {
            XtreamLibraryConfig.updateFolderModeVisibility('series', true);
        });
    }

    // Live TV event handlers
    var btnLoadLiveCategories = document.getElementById('btnLoadLiveCategories');
    if (btnLoadLiveCategories) {
        btnLoadLiveCategories.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.loadLiveCategories();
        });
    }

    var btnRefreshLiveTvCache = document.getElementById('btnRefreshLiveTvCache');
    if (btnRefreshLiveTvCache) {
        btnRefreshLiveTvCache.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.refreshLiveTvCache();
        });
    }

    // Live channel mode radio — show/hide the custom selection UI on change.
    var liveModeRadios = document.getElementsByName('LiveChannelMode');
    for (var i = 0; i < liveModeRadios.length; i++) {
        liveModeRadios[i].addEventListener('change', function () {
            XtreamLibraryConfig.updateLiveChannelModeVisibility();
            // Whether a channel box shows ticked depends on the mode (GitHub #195).
            XtreamLibraryConfig.redrawExpandedLiveChannelPanels();

            // The auto-load on page open reads the *saved* mode, so switching into a mode that
            // needs the category list would otherwise reveal an empty panel until the user found
            // the Load Categories button.
            var mode = XtreamLibraryConfig.getLiveChannelMode();
            var needsList = (mode === 'Custom' || mode === 'ExcludeSelected');
            var alreadyLoaded = document.querySelectorAll('input[data-category-type="live"]').length > 0;
            if (needsList && !alreadyLoaded) {
                XtreamLibraryConfig.loadLiveCategories();
            }
        });
    }

    // Live category search — instant client-side filter on the rendered list.
    var liveCategorySearch = document.getElementById('liveCategorySearch');
    if (liveCategorySearch) {
        liveCategorySearch.addEventListener('input', function () {
            XtreamLibraryConfig.filterLiveCategoryList();
        });
    }

    // Provider selector
    var selActiveProvider = document.getElementById('selActiveProvider');
    if (selActiveProvider) {
        selActiveProvider.addEventListener('change', function () {
            XtreamLibraryConfig.updateActiveProviderFromUI();
            var newIndex = parseInt(this.value);
            XtreamLibraryConfig.loadProviderIntoUI(newIndex);
        });
    }

    // GitHub #99. Renaming redraws the dropdown as you type, so the label you are about to pick
    // from is the one you just typed. activeProviderIndex is read inside the handler rather than
    // captured here: a keystroke landing while the dropdown is switching would otherwise write the
    // name onto whichever provider happened to be active when the page loaded.
    var txtName = document.getElementById('txtName');
    if (txtName) {
        txtName.addEventListener('input', function () {
            var p = XtreamLibraryConfig.providers[XtreamLibraryConfig.activeProviderIndex];
            if (!p) return;
            p.Name = this.value.trim();
            XtreamLibraryConfig.renderProviderSelector();
        });
    }

    var btnAddProvider = document.getElementById('btnAddProvider');
    if (btnAddProvider) {
        btnAddProvider.addEventListener('click', function (e) {
            e.preventDefault();
            XtreamLibraryConfig.updateActiveProviderFromUI();
            var newIndex = XtreamLibraryConfig.providers.length;
            XtreamLibraryConfig.providers.push(XtreamLibraryConfig.makeDefaultProvider(newIndex));
            XtreamLibraryConfig.renderProviderSelector();
            XtreamLibraryConfig.loadProviderIntoUI(newIndex);
        });
    }

    var btnRemoveProvider = document.getElementById('btnRemoveProvider');
    if (btnRemoveProvider) {
        btnRemoveProvider.addEventListener('click', function (e) {
            e.preventDefault();
            if (!confirm(XtreamLibraryConfig.removeProviderPrompt())) return;
            XtreamLibraryConfig.removeActiveProvider();
        });
    }

    // Cleanup intervals on page unload
    window.addEventListener('beforeunload', function () {
        if (XtreamLibraryConfig.progressInterval) {
            clearInterval(XtreamLibraryConfig.progressInterval);
        }
        if (XtreamLibraryConfig.completionInterval) {
            clearInterval(XtreamLibraryConfig.completionInterval);
        }
        if (XtreamLibraryConfig.dashboardProgressInterval) {
            clearInterval(XtreamLibraryConfig.dashboardProgressInterval);
        }
    });

    XtreamLibraryConfig.loadConfig();
}

// Try multiple initialization methods for compatibility.
// Guarded on `document` so the file can also be required from Node by the tests under tests/js:
// everything above this point is a plain object literal and a function declaration, so requiring
// it costs nothing and starts no page lifecycle, no timers and no requests.
if (typeof document !== 'undefined') {
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initXtreamLibraryConfig);
    } else {
        initXtreamLibraryConfig();
    }
}

// Not present in the browser, where this loads as a plain script and `module` is undefined.
if (typeof module !== 'undefined' && module.exports) {
    module.exports = XtreamLibraryConfig;
}

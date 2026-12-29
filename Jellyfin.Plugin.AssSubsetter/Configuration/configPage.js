var AssSubsetterConfig = {
    pluginUniqueId: '7d13aa46-8b4a-ce85-9648-2cf4f52b8222',
    // Used when a setting is missing or left blank; keep in step with PluginConfiguration.cs.
    defaults: {
        MaxCacheSizeMB: 1024,
        FontHistoryRetentionCount: 3,
        FontInventoryScanConcurrency: 4,
        FontDeepAnalysisConcurrency: 2,
        PrefetchTriggerPercent: 85,
        AssToSupFrameRate: 24
    }
};

var i18nStrings = {
    zh: {
        subtitleMode: '字幕处理模式',
        customFontDirs: '自定义源字体目录',
        protectedFontDirs: '受保护字体目录',
        preferredFontDirs: '优先字体目录',
        scanFrameRate: '扫描帧率',
        waitForSupConversion: '未命中缓存时等待 SUP 转码',
        maxCacheSize: '最大缓存容量限制 (MB)',
        fontHistoryRetention: '分析报告及发布代次保留数量',
        fontInventoryScanConcurrency: '库存扫描并发数',
        fontDeepAnalysisConcurrency: '字体深度分析并发数',
        scheduledFontMaintenance: '计划字体维护任务',
        enableScheduledFontAnalysis: '更新字体库存、分析重复项及清理历史',
        enableScheduledFontQuarantine: '隔离已验证的重复字体及清理过期隔离项',
        enableScheduledFontRenaming: '按配置的规则重命名字体',
        enableAutoScan: '开启自动扫描预处理',
        enablePrefetch: '开启播放时提前处理下一集',
        prefetchTrigger: '提前处理触发进度',
        fallbackOnError: '异常时回退至原版字幕',
        saveBtn: '保存',
        optSubsetting: '字体子集化',
        optConvertSup: '转换为 SUP 位图字幕',
        optGenerateMks: '生成 MKS（实验性）',
        descSubtitleMode: '选择字幕处理方式。MKS 生成为实验性功能，面向 mpv 等兼容播放器，必须手动启用，不会根据客户端自动选择。各模式互斥。',
        descCustomFontDirs: '例如：/fonts/my_anime_fonts;/media/extra_fonts。多个路径请用分号 ; 隔开。(系统默认字体目录已被自动包含，无需填写)',
        descProtectedFontDirs: '重复字体清理和重命名永远不得修改的附加目录。',
        descPreferredFontDirs: '运行时查找和重复项保留时优先选择的目录。',
        descScanFrameRate: 'ASS 转 SUP 时的渲染采样帧率。值越高动画越流畅但文件越大（推荐值: 24）。视频分辨率从元数据自动获取。',
        descWaitForSupConversion: '开启后，未命中缓存的字幕请求会等待 SUP 转码完成，可能需要几十秒至数分钟。关闭时会先返回原版字幕，并在后台转码供之后的请求使用。',
        descMaxCacheSize: '处理后的临时字幕缓存文件的最大总体积。达到上限后将自动清理最久没有使用的缓存（推荐值: 1024）。',
        descFontHistoryRetention: '仅保留最近 N 批分析报告及对应发布代次；填 0 表示全部保留。当前发布的库存及其分析报告、待执行或执行中操作引用的报告不会被清理。',
        descFontInventoryScanConcurrency: '同时用于库存扫描和发布前校验。默认值为 4，设为 1 时串行。实际并发数不超过 Jellyfin 进程可用的逻辑处理器数。',
        descFontDeepAnalysisConcurrency: '默认值为 2，设为 1 时串行。实际并发数不超过 Jellyfin 进程可用的逻辑处理器数。',
        descAutoScan: '开启后，媒体库新增视频或更新已有视频（如探测文件、刷新元数据）时，会在后台预处理该视频的外挂 ASS 字幕缓存。缓存已满时只替换 7 天没有使用的缓存；没有这样的缓存时，等播放时再处理。',
        descPrefetch: '开启后，当检测到用户播放进度接近当前剧集结尾时，自动在后台提前处理下一集的所有 ASS 字幕。',
        descPrefetchTrigger: '当播放进度达到此百分比时触发下一集的提前处理（推荐值: 85）。',
        descFallback: '开启后，如果处理失败将无缝返回原始字幕，确保播放不中断。',
        generalSettingsTab: '常规设置',
        fontManagementTab: '字体管理',
        fontOverviewTab: '概览',
        fontMissingTab: '缺失字体',
        missingIntro: '列出字体库里找不到的字体，以及找到了但缺字的字体；展开字体可看到受影响的字幕。范围是媒体库中全部外挂 ASS 字幕，不含视频内封的字幕。',
        checkMissingFonts: '查找缺失字体',
        missingNever: '还没有检查过。结果保留到 Jellyfin 重启为止。',
        missingRunning: '正在检查：{0} / {1} 个视频',
        missingStarting: '正在列出视频…',
        missingFailed: '上次检查失败，详见 Jellyfin 日志。',
        missingStale: '检查之后字体库或字幕处理模式有变化，请重新检查。',
        missingSummary: '{0} 检查了 {1} 个字幕，{2} 个视频缺少字体或字。',
        missingNone: '{0} 检查了 {1} 个字幕，没有缺少的字体。',
        missingUnreadable: '{0} 个字幕无法读取，详见 Jellyfin 日志。',
        missingNotFound: '找不到字体',
        missingLacksCharacters: '缺 {0} 个字',
        missingUsedCharacters: '用到 {0} 个字',
        missingVideoCount: '影响 {0} 个视频',
        missingMatchedFont: '匹配到的字体',
        missingCharacters: '缺少的字',
        missingMoreCharacters: '另有 {0} 个字未列出',
        missingVideos: '受影响的字幕',
        missingMoreVideos: '显示更多（还有 {0} 个视频）',
        fontAnalysisTab: '分析报告',
        fontQuarantineTab: '隔离区',
        fontRenameTab: '文件名重命名',
        fontDatabaseTab: '数据库健康',
        overviewIntro: '汇总字体库存和最新一次分析的结果。分析完成后，到“分析报告”中查看并隔离重复字体。',
        overviewScanChanges: '上次扫描变更原因',
        overviewAnalysisValidity: '分析结论有效性',
        analysisCurrent: '分析有效',
        analysisStale: '分析已过期',
        renameIntro: '核对每个文件的原文件名和目标文件名。点击卡片选中后执行重命名；已重命名的文件可以回滚。',
        subtitleSettingsSection: '字幕处理',
        fontDirectorySection: '字体目录',
        technicalDetails: '技术详情：发布规则、数据库与处理耗时',
        filterPanel: '筛选',
        filterPanelActive: '筛选 · 已启用 {0} 项',
        selectPage: '全选本页',
        deselectPage: '取消全选本页',
        selectedItemsStatus: '已选 {0} 项',
        quarantineExpired: '已到期，可清除',
        renameTargetMissing: '没有目标文件名',
        directoryLabel: '目录',
        analyzeFonts: '分析字体',
        exportReport: '导出报告',
        analysisBatch: '分析批次',
        quarantineIntro: '按文件当前状态查看隔离结果；已隔离文件可选择恢复。',
        quarantineStatusFilter: '隔离状态',
        refreshQuarantine: '刷新隔离区',
        quarantineDone: '已隔离',
        quarantineFailed: '隔离失败',
        quarantineWaiting: '待隔离',
        quarantinePath: '隔离存放路径',
        quarantineTargetPath: '目标隔离路径',
        quarantineStopped: '已停止',
        quarantineStoppedNote: '处理这个字体的请求已经结束。字体仍在原来的文件夹中，可以在报告中重新选择；如果它已复制到隔离区，下次启动或分析时恢复流程可能会完成隔离。',
        quarantineAlreadyActiveFiles: '{0} 个所选字体已经隔离或正在等待隔离，已从选择中移除。请检查剩余的选择后再试。',
        operationPollFailed: '多次无法读取操作请求 #{0} 的状态，已停止跟踪：{1}。刷新页面可再次查看。',
        // Keyed by the stable code that starts a server failure message; the codes marked in detailedFailureCodes keep the system's own detail.
        failureCodes: {
            'permission-denied': 'Jellyfin 无法移动或移除源字体。请检查源文件所在目录是否允许 jellyfin 用户写入。',
            'file-in-use': '另一个程序正在打开源字体。请关闭它后重新隔离。',
            'restore-permission-denied': 'Jellyfin 无法把字体写回原文件夹或移除隔离副本。请检查原文件夹是否允许 jellyfin 用户写入。',
            'restore-file-in-use': '另一个程序正在打开这个字体或它的隔离副本。请关闭它后重新恢复。',
            'interrupted': 'Jellyfin 在这个请求运行时停止了。启动时已恢复相关文件；如仍需要，请重新提交请求。',
            'io-failure': '文件操作失败',
            'unsafe-file': '无法安全读取文件',
            'unsafe-directory': '无法安全检查目录',
            'directory-create-failed': '无法创建目录',
            'directory-remove-failed': '无法移除目录'
        },
        renamePendingFilter: '待处理',
        refreshRenameCandidates: '刷新重命名候选',
        renameCandidatesPending: '等待生成重命名候选',
        renameCandidatesRunning: '正在生成重命名候选',
        renameCandidatesReady: '重命名候选已生成',
        renameCandidatesStale: '重命名候选已过期',
        renameCandidatesFailed: '重命名候选生成失败',
        renameCandidatesGenerated: '上次生成：{0}',
        renameCandidatesNeedAnalysis: '请先完成字体扫描与分析',
        renameFailedFilter: '失败', renameRenamedFilter: '已重命名', renameRolledbackFilter: '已回滚',
        publicationHelp: '只有完整成功的扫描，且文件、目录设置或分析证据版本有变化时，才发布新的库存代次和分析批次；没有变化时沿用当前结果，失败或取消的扫描不发布。',
        staleReasonLabels: { 'files-changed': '文件已变化', 'analysis-incomplete': '分析未完成', 'generation-superseded': '源代次已被替代', 'analysis-superseded': '分析批次已被替代', 'directory-policy-changed': '目录策略已变化', 'evidence-version-changed': '分析证据版本已变化', 'initial-scan': '首次扫描' },
        lastScanChanged: '上次扫描：发布新代次和分析', lastScanUnchanged: '上次扫描：无变化，沿用代次和分析',

        renameSkippedFilter: '已跳过',
        analysisIntro: '可隔离文件按整文件替代方案合并展示；冲突与覆盖差异保留独立报告。展开卡片查看字体比对与评分依据。',
        replacementTitle: '已验证可隔离文件',
        replacementSummary: '{0} 个保留文件 · {1} 个可隔离文件',
        retainedFilesTitle: '保留文件',
        candidateFilesTitle: '可隔离文件',
        replacementEvidence: '展开字体比对与评分依据',
        selectedFilesStatus: '已选 {0} 个文件（包含其他页的选择）',
        clearSelection: '清空选择',
        selectPlan: '选择本方案',
        deselectPlan: '取消选择本方案',
        moreFiles: '展开另外 {0} 个文件',
        batchColumn: '批次',
        selectColumn: '选择',
        reasonColumn: '原因',
        statusColumn: '状态',
        expiryColumn: '到期时间',
        errorColumn: '错误',
        oldPathColumn: '原路径',
        previousPage: '上一页',
        nextPage: '下一页',
        jumpToPage: '跳转页',
        pageNumber: '第 {0} 页',
        quarantineSelected: '隔离所选',
        quarantineAllVerified: '隔离全部已验证项',
        restoreSelected: '恢复所选字体',
        purgeExpired: '清除过期项',
        normalizeSelected: '重命名所选',
        rollbackSelected: '回滚所选',
        performanceSamples: '性能样本',
        phaseColumn: '阶段',
        durationColumn: '耗时',
        itemsColumn: '项目数',
        reusedColumn: '复用数',
        recordedColumn: '记录时间',
        rebuildDerivedData: '重建派生数据',
        loadingState: '正在加载…',
        emptyState: '没有可显示的记录。',
        errorState: '加载失败：{0}',
        operationError: '请求失败：{0}',
        labelSeparator: '：',
        listSeparator: '、',
        // Keyed by the stable code the management API returns with an error.
        serverErrors: {
            'analysis-stale': '所选分析已过期或不是最新分析，请刷新报告或重新分析后再操作。',
            'quarantine-already-active': '部分所选字体已经隔离或正在等待隔离，请刷新报告后重新选择。',
            'invalid-analysis-batch': '分析批次编号无效。',
            'font-library-empty': '字体库是空的。请先在“概览”中点“分析字体”。'
        },
        selectRequired: '请先选择至少一个项目。',
        operationStatus: '操作请求 #{0}：{1}',
        operationFailed: '操作请求 #{0}：{1}。{2}',
        pageStatus: '第 {0} 页，共 {1} 条',
        groupHeading: '分组 #{0} · {1} 个文件 · {2} 个 Face',
        groupFilesTitle: '组内文件',
        groupPairsTitle: '组内比对 · {0} 条',
        groupOtherPairs: '其他组内比对 · {0} 条',
        groupTechnicalTitle: '判定依据与保留原因',
        groupConstraintsTitle: '判定条件',
        groupReasonsTitle: '保留原因',
        groupFacesLabel: '包含的 Face',
        groupFaceCount: '{0} 个 Face',
        groupReclaimable: '可回收 {0}',
        groupNoPairs: '没有保存组内比对证据。',
        // Keyed by the backend's retention reason codes (RetentionReason.Codes); {0} is the replacement file.
        retentionReasons: {
            quality: '按质量评分和稳定顺序保留。',
            protectedDirectory: '所在目录受保护，必须保留。',
            linkedPath: '存在关联路径，不参与清理。',
            incompleteEvidence: '分类证据不完整，必须保留。',
            directReplacement: '已由保留文件 #{0} 直接替代。'
        },
        collectionImpactText: '文件 #{0} 包含 {1} 个 Face；同一文件中还有 {2} 个 Face。',
        constraintLabels: {
            'classification.incomplete': '分类证据不完整', 'coverage.intersection': '字符覆盖相交', 'coverage.superset': '字符覆盖为超集',
            'face.index': '集合内 Face 索引', 'glyphs.incomplete': '字形证据不完整', 'identity.independent': '字体标识独立',
            'identity.same': '字体标识相同', 'name.postscript': 'PostScript 名称', 'semantics.all': '语义内容一致',
            'semantics.conflict': '语义内容冲突', 'semantics.hinting': '字形微调', 'semantics.layout': '排版规则',
            'semantics.metadata': '仅元数据差异', 'version.orderable': '版本可排序', 'version.newer': '新版本替代旧版本',
            'face.strict-fingerprint': 'Face 表内容完全相同', 'file.same-physical': '同一物理文件的两个路径',
            'glyphs.bounded-difference': '少量字形不同', 'glyphs.common-equal': '共有字符的字形相同',
            'name.cross-reference': '名称交叉引用冲突', 'verification.incomplete': '功能验证不完整',
            'verification.load-incomplete': '加载验证未通过'
        },
        showEvidence: '查看证据详情',
        showNamingDetails: '查看命名依据',
        reportPath: '字体 {0}',
        comparisonEvidence: '比对依据',
        verificationDetails: '验证结果',
        deferredVerification: '无法验证的项目',
        notApplicableVerification: '不适用的项目',
        verificationHint: '“无法验证”表示当前环境缺少检测能力或尚无法证明结果；“不适用”表示字体未声明该可选特性。两者都不算校验失败，也不获得质量加分。',
        embeddingHint: '嵌入权限读取 OS/2 fsType：只有值为 0 时标为无限制；其它值可能仍允许受限用途。',
        modifiedScoreHint: '“最新修改加分”不是时间戳：扫描范围内修改时间最新的文件得 5 分，其余为 0 分。',
        fileCanReplace: '字体 {0} 可替代字体 {1}',
        yesValue: '是',
        noValue: '否',
        collisionFingerprint: '冲突指纹',
        diagnosticLabel: '诊断信息',
        fileNumber: '文件 #{0}',
        differenceTypes: '不同的内容区域',
        pairFace: '字体 {0} · Face #{1}',
        familyLabel: '字体家族',
        styleLabel: '样式',
        weightLabel: '字重',
        widthLabel: '字宽',
        italicLabel: '倾斜',
        postScriptLabel: 'PostScript 名称',
        versionLabel: '版本',
        digestLabel: '严格内容指纹',
        sharedNamesLabel: '双方共用的名称',
        moreFieldDifferences: '另有 {0} 项字段差异，见证据详情',
        handlingAdvice: '处理建议',
        missingDiagnosticHint: '此批次没有保存具体失败原因；重新分析后可查看诊断。',
        unclassifiablePairState: '关系无法分类',
        unclassifiableFileState: '文件无法分类',
        unclassifiableFileGuidance: '当前无法证明此文件的 Unicode 字符覆盖，不能参与自动去重或隔离。文件名可提示款式，但不能证明字形和字符映射关系；请保留原文件并检查 cmap。',
        conflictGuidance: {
            versionConflict: '两个版本的内容不同。请确认字幕实际使用的版本并测试显示效果；确认前保留两份，不按版本号自动删除。',
            sameIdentityContentConflict: '名称和样式相同，但内容不一致。请逐一预览字幕使用到的字符，再决定保留哪份。',
            postScriptNameConflict: '两个不同字体声明了相同的 PostScript 名称，按名称选取可能产生歧义。请核对实际使用路径和显示效果，再手动整理。',
            crossNameConflict: '双方有相同的别名，但字体标识或样式不同。先核对下方共用名称及双方样式；不同字重或斜体通常都应保留。',
            unclassifiable: '缺少完整的深度校验证据；当前不会建议隔离。先查看失败原因，再重新分析或检查原文件。',
            unclassifiableDifferentStyle: '双方的字重或样式不同，通常应保留两份。深度校验失败，暂不能判定内容能否互相替代；请查看失败原因。'
        },
        semanticDifferenceLabels: {
            metadata: '名称与元数据', mapping: '字符映射', outlinesAndMetrics: '字形与度量',
            layout: '排版规则', hinting: '字形微调', colorAndBitmap: '彩色或位图',
            variation: '可变字体', otherFunctional: '其他功能表'
        },
        differingCodePoints: '差异码点',
        collectionFaceImpact: '集合影响',
        scoreBreakdown: '评分明细',
        retainedRationale: '保留原因',
        overviewFiles: '已发布文件',
        overviewFaces: '已发布 Face',
        overviewAnalysis: '最新分析批次',
        overviewCandidates: '候选对',
        overviewGroups: '重复组',
        overviewBytes: '可回收空间',
        overviewGeneration: '已发布代次',
        overviewEligible: '可隔离文件数',
        relationshipFilter: '关系',
        unclassifiableFilter: '无法分类状态',
        onlyUnclassifiable: '仅无法分类',
        excludeUnclassifiable: '排除无法分类',
        directoryFilter: '精确目录',
        technologyFilter: '字体技术',
        actionFilter: '动作',
        allValues: '全部',
        applyFilters: '应用筛选',
        databaseChecked: '健康检查时间',
        databaseSchema: '架构版本',
        databaseJournal: '日志模式',
        databaseSize: '数据库大小',
        databaseRecovery: '已保留损坏数据库',
        notAvailable: '无',
        exportComplete: '分析批次 #{0} 的报告已导出。',
        confirmAllVerifiedFirst: '将准备隔离当前批次的全部已验证重复字体。是否继续查看最终确认？',
        confirmAllVerified: '最终确认：隔离分析批次 {batchId} 中 {itemCount} 个物理文件，共 {bytes} 字节。此操作将由计划任务执行。是否继续？',
        confirmPurge: '永久删除所有已到期（隔离满 30 天）的隔离副本？删除后无法恢复。',
        confirmRebuild: '确认请求重建字体派生数据？',
        relationshipLabels: {
            identicalFileHash: '文件哈希相同', strictFaceDuplicate: '字体面严格重复',
            renderingAndLayoutEquivalent: '渲染与排版等效', metadataOnlyDifference: '仅元数据不同',
            coverageSuperset: '字符覆盖为超集', coverageVariant: '字符覆盖不同',
            smallGlyphDifference: '少量字形差异', layoutOnlyDifference: '仅排版差异',
            hintingOnlyDifference: '仅微调差异', versionConflict: '版本冲突',
            sameIdentityContentConflict: '同名内容冲突', postScriptNameConflict: 'PostScript 名称冲突',
            crossNameConflict: '跨名称冲突', independent: '独立字体', unclassifiable: '无法分类'
        },
        actionLabels: { retain: '保留', quarantineCandidate: '可隔离候选', reportOnly: '仅报告', conflict: '冲突' },
        decisionLabels: ['保留', '可隔离候选'],
        verificationLabels: {
            checksums: '校验和', embeddingRights: '嵌入权限', skia: 'Skia 渲染',
            harfbuzz: 'HarfBuzz 排版', freetype: 'FreeType', libass: 'libass',
            layout: '排版', vertical: '竖排', color: '彩色字体', axes: '可变轴'
        },
        verificationStates: { Unknown: '无法验证', Passed: '通过', Failed: '未通过', NotApplicable: '不适用' },
        embeddingStates: { Unknown: 'OS/2 信息不足，无法判断', Passed: '无限制嵌入', Failed: '非无限制嵌入' },
        scoreComponents: { content: '内容', version: '版本', technical: '技术', names: '命名', modified: '最新修改加分' },
        analysisStatuses: ['运行中', '已完成', '已过期', '失败'],
        renameStatuses: ['待处理', '移动中', '临时文件', '已重命名', '回滚中', '已回滚', '目标已占用', '证据已变化', '正在使用', '已跳过', '文件操作失败'],
        quarantineStatuses: ['待隔离', '暂存完成', '已隔离', '已恢复', '已清除', '证据已变化', '替代字体缺失', '目标已占用', '校验失败', '文件操作失败', '已取消', '恢复中', '已复制待移除源文件'],
        renameErrors: {
            'already-normalized': '文件名已经规范',
            'destination-occupied': '目标路径已被占用',
            'protected-or-not-custom': '受保护目录或非自定义字体目录',
            'unclassifiable-or-link': '无法分类或链接文件',
            'in-use': '文件正在使用',
            'source-missing': '源文件不存在',
            'hard-link-or-unknown-link-count': '硬链接或链接数未知',
            'linked-path': '路径包含符号链接',
            'read-only': '目录只读',
            'lease-timeout-or-cancellation': '使用锁超时或操作已取消',
            'source-evidence-changed': '源文件证据已变化',
            'retained-replacement': '隔离区中的字体仍以此文件作为替代，恢复或清除该隔离字体前不能重命名'
        },
        phaseLabels: { 'inventory-scan': '字体库存扫描' }
    },
    en: {
        subtitleMode: 'Subtitle Processing Mode',
        customFontDirs: 'Custom Font Directories',
        protectedFontDirs: 'Protected Font Directories',
        preferredFontDirs: 'Preferred Font Directories',
        scanFrameRate: 'Scan Frame Rate',
        waitForSupConversion: 'Wait for SUP Conversion on Cache Miss',
        maxCacheSize: 'Max Cache Size (MB)',
        fontHistoryRetention: 'Analysis reports and inventory generations to retain',
        fontInventoryScanConcurrency: 'Font inventory scan concurrency',
        fontDeepAnalysisConcurrency: 'Font deep analysis concurrency',
        scheduledFontMaintenance: 'Scheduled Font Maintenance',
        enableScheduledFontAnalysis: 'Update font inventory, analyze duplicates, and prune history',
        enableScheduledFontQuarantine: 'Quarantine verified duplicates and purge expired copies',
        enableScheduledFontRenaming: 'Rename fonts using the configured rules',
        enableAutoScan: 'Enable Auto Scan Processing',
        enablePrefetch: 'Enable Prefetch Next Episode',
        prefetchTrigger: 'Prefetch Trigger Percent (%)',
        fallbackOnError: 'Fallback to Original on Error',
        saveBtn: 'Save',
        optSubsetting: 'Font Subsetting',
        optConvertSup: 'Convert to SUP/PGS',
        optGenerateMks: 'Generate MKS (Experimental)',
        descSubtitleMode: 'Choose the subtitle processing mode. MKS generation is experimental, targets compatible players such as mpv, must be enabled manually, and is never selected through client detection. The modes are mutually exclusive.',
        descCustomFontDirs: 'E.g., /fonts/my_anime_fonts;/media/extra_fonts. Separate multiple paths with a semicolon (;). (System default font directories are automatically included)',
        descProtectedFontDirs: 'Additional paths that duplicate cleanup and renaming must never modify.',
        descPreferredFontDirs: 'Paths preferred for runtime lookup and duplicate retention.',
        descScanFrameRate: 'Rendering sampling frame rate during ASS to SUP conversion. Higher values result in smoother animations but larger files (Recommended: 24). Video resolution is automatically fetched from metadata.',
        descWaitForSupConversion: 'When enabled, a subtitle request that misses the cache waits until the SUP file is converted, which can take from tens of seconds to minutes. When disabled, the original subtitle is returned at once and the SUP file is converted in the background for later requests.',
        descMaxCacheSize: 'The maximum total volume of processed temporary subtitle cache files. Once the limit is reached, the entries used longest ago are automatically cleared (Recommended: 1024).',
        descFontHistoryRetention: 'Keep the latest N analysis reports and their published inventory generations. Set to 0 to retain all. The current inventory, its analysis report, and reports referenced by pending or running operations are never removed.',
        descFontInventoryScanConcurrency: 'Applies to inventory scans and validation before publication. The default is 4. Set to 1 for serial processing. Actual concurrency is limited to the number of logical processors available to the Jellyfin process.',
        descFontDeepAnalysisConcurrency: 'The default is 2. Set to 1 for serial processing. Actual concurrency is limited to the number of logical processors available to the Jellyfin process.',
        descAutoScan: 'When enabled, the external ASS subtitles of videos added to or updated in the media library (for example after file probing or a metadata refresh) are pre-processed in the background. When the cache is full, only entries unused for 7 days are replaced; without any, the subtitle is processed when it is played.',
        descPrefetch: 'When enabled, the plugin will automatically pre-process all ASS subtitles for the next episode in the background when the user\'s playback progress nears the end of the current episode.',
        descPrefetchTrigger: 'Triggers the pre-processing of the next episode when playback progress reaches this percentage (Recommended: 85).',
        descFallback: 'When enabled, if processing fails, the original subtitle will be seamlessly returned to ensure playback is not interrupted.',
        generalSettingsTab: 'General Settings',
        fontManagementTab: 'Font Management',
        fontOverviewTab: 'Overview',
        fontMissingTab: 'Missing Fonts',
        missingIntro: 'Lists fonts the font library does not have, and fonts it has that lack characters. Open a font to see the subtitles it affects. Covers every external ASS subtitle in the media library, but not subtitles inside video files.',
        checkMissingFonts: 'Find Missing Fonts',
        missingNever: 'Not checked yet. Results are kept until Jellyfin restarts.',
        missingRunning: 'Checking: {0} of {1} videos',
        missingStarting: 'Listing videos…',
        missingFailed: 'The last check failed. See the Jellyfin log.',
        missingStale: 'The font library or the subtitle mode changed after this check. Check again.',
        missingSummary: '{0}: subtitles checked: {1}. Videos that lack fonts or characters: {2}.',
        missingNone: '{0}: subtitles checked: {1}. No fonts are missing.',
        missingUnreadable: 'Subtitles that could not be read: {0}. See the Jellyfin log.',
        missingNotFound: 'Font not found',
        missingLacksCharacters: 'Missing characters: {0}',
        missingUsedCharacters: 'Characters used: {0}',
        missingVideoCount: 'Affected videos: {0}',
        missingMatchedFont: 'Matched font',
        missingCharacters: 'Missing characters',
        missingMoreCharacters: 'Not listed: {0} more',
        missingVideos: 'Affected subtitles',
        missingMoreVideos: 'Show more (videos left: {0})',
        fontAnalysisTab: 'Analysis Reports',
        fontQuarantineTab: 'Quarantine',
        fontRenameTab: 'Filename Renaming',
        fontDatabaseTab: 'Database Health',
        overviewIntro: 'Summary of the font inventory and the latest analysis. After an analysis, review and quarantine duplicates under Analysis Reports.',
        overviewScanChanges: 'Last Scan Change Reasons',
        overviewAnalysisValidity: 'Analysis Validity',
        analysisCurrent: 'Analysis is current',
        analysisStale: 'Analysis is stale',
        renameIntro: 'Check the current and target filename of each file. Click cards to select them, then rename; renamed files can be rolled back.',
        subtitleSettingsSection: 'Subtitle Processing',
        fontDirectorySection: 'Font Directories',
        technicalDetails: 'Technical details: publication rules, database and processing times',
        filterPanel: 'Filters',
        filterPanelActive: 'Filters · {0} active',
        selectPage: 'Select page',
        deselectPage: 'Deselect page',
        selectedItemsStatus: '{0} selected',
        quarantineExpired: 'Expired; can be purged',
        renameTargetMissing: 'No target filename',
        directoryLabel: 'Directory',
        analyzeFonts: 'Analyze Fonts',
        exportReport: 'Export Report',
        analysisBatch: 'Analysis Batch',
        quarantineIntro: 'View each font by its current quarantine state. Quarantined files can be selected for restore.',
        quarantineStatusFilter: 'Quarantine status',
        refreshQuarantine: 'Refresh quarantine',
        quarantineDone: 'Quarantined',
        quarantineFailed: 'Failed',
        quarantineWaiting: 'Pending',
        quarantinePath: 'Quarantine path',
        quarantineTargetPath: 'Target quarantine path',
        quarantineStopped: 'Stopped',
        quarantineStoppedNote: 'The request that was handling this font has ended. The font is still in its original folder and can be selected again in the report; if it was already copied, recovery may finish quarantining it at the next startup or analysis.',
        quarantineAlreadyActiveFiles: '{0} selected font(s) are already quarantined or waiting for quarantine and were removed from the selection. Check the remaining selection and try again.',
        operationPollFailed: 'Stopped following operation request #{0} after repeated read failures: {1}. Reload the page to check it again.',
        // Keyed by the stable code that starts a server failure message; the codes marked in detailedFailureCodes keep the system's own detail.
        failureCodes: {
            'permission-denied': 'Jellyfin cannot move or remove the source font. Check write access to the source file parent directory for the jellyfin user.',
            'file-in-use': 'Another program has the source font open. Close it and run quarantine again.',
            'restore-permission-denied': 'Jellyfin cannot write the font back to its folder or remove its quarantine copy. Check write access to the original folder for the jellyfin user.',
            'restore-file-in-use': 'Another program has the font or its quarantine copy open. Close it and restore again.',
            'interrupted': 'Jellyfin stopped while this request was running. Its files were recovered at startup; submit the request again if it is still needed.',
            'io-failure': 'File I/O failed',
            'unsafe-file': 'The file cannot be read safely',
            'unsafe-directory': 'The directory cannot be checked safely',
            'directory-create-failed': 'Cannot create the directory',
            'directory-remove-failed': 'Cannot remove the directory'
        },
        renamePendingFilter: 'Pending',
        refreshRenameCandidates: 'Refresh rename candidates',
        renameCandidatesPending: 'Waiting to generate rename candidates',
        renameCandidatesRunning: 'Generating rename candidates',
        renameCandidatesReady: 'Rename candidates are ready',
        renameCandidatesStale: 'Rename candidates are stale',
        renameCandidatesFailed: 'Rename candidate generation failed',
        renameCandidatesGenerated: 'Last generated: {0}',
        renameCandidatesNeedAnalysis: 'Complete a font scan and analysis first',
        renameFailedFilter: 'Failed', renameRenamedFilter: 'Renamed', renameRolledbackFilter: 'Rolled back',
        publicationHelp: 'Only a complete, successful scan that finds changed files, directory settings or evidence version publishes a new inventory generation and analysis batch. Otherwise the current results stay; failed or cancelled scans publish nothing.',
        staleReasonLabels: { 'files-changed': 'Files changed', 'analysis-incomplete': 'Analysis incomplete', 'generation-superseded': 'Source generation superseded', 'analysis-superseded': 'Analysis superseded', 'directory-policy-changed': 'Directory policy changed', 'evidence-version-changed': 'Evidence version changed', 'initial-scan': 'Initial scan' },
        lastScanChanged: 'Last scan: new generation and analysis published', lastScanUnchanged: 'Last scan: unchanged, generation and analysis reused',

        renameSkippedFilter: 'Skipped',
        analysisIntro: 'Verified whole-file replacement plans are shown once. Conflicts and coverage differences remain separate findings. Expand a card for comparisons and scoring.',
        replacementTitle: 'Verified files ready for quarantine',
        replacementSummary: '{0} retained files · {1} quarantine candidates',
        retainedFilesTitle: 'Retained files',
        candidateFilesTitle: 'Quarantine candidates',
        replacementEvidence: 'Show Face comparisons and scoring',
        selectedFilesStatus: '{0} files selected (including other pages)',
        clearSelection: 'Clear selection',
        selectPlan: 'Select this plan',
        deselectPlan: 'Deselect this plan',
        moreFiles: 'Show {0} more files',
        batchColumn: 'Batch',
        selectColumn: 'Select',
        reasonColumn: 'Reason',
        statusColumn: 'Status',
        expiryColumn: 'Expires',
        errorColumn: 'Error',
        oldPathColumn: 'Original Path',
        previousPage: 'Previous',
        nextPage: 'Next',
        jumpToPage: 'Go to page',
        pageNumber: 'Page {0}',
        quarantineSelected: 'Quarantine Selected',
        quarantineAllVerified: 'Quarantine all verified',
        restoreSelected: 'Restore Selected Fonts',
        purgeExpired: 'Purge Expired',
        normalizeSelected: 'Rename Selected',
        rollbackSelected: 'Rollback Selected',
        performanceSamples: 'Performance Samples',
        phaseColumn: 'Phase',
        durationColumn: 'Duration',
        itemsColumn: 'Items',
        reusedColumn: 'Reused',
        recordedColumn: 'Recorded',
        rebuildDerivedData: 'Rebuild Derived Data',
        loadingState: 'Loading…',
        emptyState: 'No records to display.',
        errorState: 'Unable to load: {0}',
        operationError: 'Request failed: {0}',
        labelSeparator: ': ',
        listSeparator: ', ',
        // Keyed by the stable code the management API returns with an error.
        serverErrors: {
            'analysis-stale': 'The selected analysis is stale or no longer the latest. Refresh the report or run a new analysis first.',
            'quarantine-already-active': 'Some selected fonts are already quarantined or waiting for quarantine. Refresh the report and select again.',
            'invalid-analysis-batch': 'The analysis batch number is invalid.',
            'font-library-empty': 'The font library is empty. Run Analyze Fonts under Overview first.'
        },
        selectRequired: 'Select at least one item first.',
        operationStatus: 'Operation request #{0}: {1}',
        operationFailed: 'Operation request #{0}: {1}. {2}',
        pageStatus: 'Page {0}, {1} total records',
        groupHeading: 'Group #{0} · {1} files · {2} Faces',
        groupFilesTitle: 'Files in this group',
        groupPairsTitle: 'Within-group comparisons · {0}',
        groupOtherPairs: 'Other within-group comparisons · {0}',
        groupTechnicalTitle: 'Decision evidence and retention reasons',
        groupConstraintsTitle: 'Decision constraints',
        groupReasonsTitle: 'Retention reasons',
        groupFacesLabel: 'Faces in file',
        groupFaceCount: '{0} Faces',
        groupReclaimable: 'Reclaimable {0}',
        groupNoPairs: 'No within-group comparison evidence was saved.',
        // Keyed by the backend's retention reason codes (RetentionReason.Codes); {0} is the replacement file.
        retentionReasons: {
            quality: 'Retained by quality score and stable tie-breaks.',
            protectedDirectory: 'Directory is protected; file must be retained.',
            linkedPath: 'Linked paths prevent cleanup.',
            incompleteEvidence: 'Classification evidence is incomplete; file must be retained.',
            directReplacement: 'Directly replaced by retained file #{0}.'
        },
        collectionImpactText: 'File #{0} contains {1} Faces; {2} other Faces share that file.',
        constraintLabels: {
            'classification.incomplete': 'Incomplete classification', 'coverage.intersection': 'Overlapping coverage', 'coverage.superset': 'Coverage superset',
            'face.index': 'Collection Face index', 'glyphs.incomplete': 'Incomplete glyph proof', 'identity.independent': 'Independent identity',
            'identity.same': 'Same identity', 'name.postscript': 'PostScript name', 'semantics.all': 'Matching semantic content',
            'semantics.conflict': 'Conflicting semantic content', 'semantics.hinting': 'Hinting', 'semantics.layout': 'Layout',
            'semantics.metadata': 'Metadata difference', 'version.orderable': 'Orderable version', 'version.newer': 'Newer release replaces the older one',
            'face.strict-fingerprint': 'Identical Face tables', 'file.same-physical': 'Two paths of one physical file',
            'glyphs.bounded-difference': 'A few glyphs differ', 'glyphs.common-equal': 'Shared characters use identical glyphs',
            'name.cross-reference': 'Conflicting name cross-reference', 'verification.incomplete': 'Incomplete functional verification',
            'verification.load-incomplete': 'Load verification not passed'
        },
        showEvidence: 'View evidence',
        showNamingDetails: 'View naming evidence',
        reportPath: 'Font {0}',
        comparisonEvidence: 'Comparison evidence',
        verificationDetails: 'Verification',
        deferredVerification: 'Checks without proof',
        notApplicableVerification: 'Not applicable',
        verificationHint: 'Unavailable proof means the environment lacks a verifier or the result could not be established. Not applicable means the font does not declare that optional feature. Neither is a failure or earns quality points.',
        embeddingHint: 'Embedding rights come from OS/2 fsType. Only 0 is marked unrestricted; other values may still permit limited uses.',
        modifiedScoreHint: 'Newest modification bonus is a score, not a timestamp: the newest file in the scan receives 5 points; others receive 0.',
        fileCanReplace: 'Font {0} can replace font {1}',
        yesValue: 'Yes',
        noValue: 'No',
        collisionFingerprint: 'Collision fingerprint',
        diagnosticLabel: 'Diagnostic',
        fileNumber: 'File #{0}',
        differenceTypes: 'Different content areas',
        pairFace: 'Font {0} · Face #{1}',
        familyLabel: 'Family',
        styleLabel: 'Style',
        weightLabel: 'Weight',
        widthLabel: 'Width',
        italicLabel: 'Italic',
        postScriptLabel: 'PostScript name',
        versionLabel: 'Version',
        digestLabel: 'Strict content digest',
        sharedNamesLabel: 'Names shared by both',
        moreFieldDifferences: '{0} more field differences in evidence details',
        handlingAdvice: 'Suggested handling',
        missingDiagnosticHint: 'This batch did not save a specific failure reason; rerun analysis for diagnostics.',
        unclassifiablePairState: 'Relationship unclassifiable',
        unclassifiableFileState: 'File unclassifiable',
        unclassifiableFileGuidance: 'This file has no proven Unicode coverage and cannot enter automatic deduplication or quarantine. Its filename may suggest a style but cannot establish glyph or mapping equivalence; keep the source file and inspect cmap.',
        conflictGuidance: {
            versionConflict: 'The versions contain different content. Check which version subtitles use and test rendering; keep both until verified.',
            sameIdentityContentConflict: 'The name and style match but content differs. Preview characters used by subtitles before choosing either file.',
            postScriptNameConflict: 'Different fonts declare the same PostScript name, making name-based selection ambiguous. Check the actual path and rendering before manual cleanup.',
            crossNameConflict: 'These fonts share an alias but have different identities or styles. Compare the shared name and each style below; distinct weights or italics usually belong together.',
            unclassifiable: 'Deep verification is incomplete, so quarantine is not suggested. Read the failure reason, then reanalyze or inspect the source file.',
            unclassifiableDifferentStyle: 'The weights or styles differ, so both usually belong together. Deep verification failed; review the reason before judging whether either can replace the other.'
        },
        semanticDifferenceLabels: {
            metadata: 'Names and metadata', mapping: 'Character mapping', outlinesAndMetrics: 'Outlines and metrics',
            layout: 'Layout rules', hinting: 'Hinting', colorAndBitmap: 'Color or bitmap',
            variation: 'Variable axes', otherFunctional: 'Other functional tables'
        },
        differingCodePoints: 'Differing code points',
        collectionFaceImpact: 'Collection impact',
        scoreBreakdown: 'Score breakdown',
        retainedRationale: 'Retained rationale',
        overviewFiles: 'Published Files',
        overviewFaces: 'Published Faces',
        overviewAnalysis: 'Latest Analysis Batch',
        overviewCandidates: 'Candidate Pairs',
        overviewGroups: 'Duplicate Groups',
        overviewBytes: 'Reclaimable Space',
        overviewGeneration: 'Published Generation',
        overviewEligible: 'Eligible Quarantine Files',
        relationshipFilter: 'Relationship',
        unclassifiableFilter: 'Unclassifiable State',
        onlyUnclassifiable: 'Only unclassifiable',
        excludeUnclassifiable: 'Exclude unclassifiable',
        directoryFilter: 'Exact Directory',
        technologyFilter: 'Technology',
        actionFilter: 'Action',
        allValues: 'All',
        applyFilters: 'Apply Filters',
        databaseChecked: 'Health Checked',
        databaseSchema: 'Schema Version',
        databaseJournal: 'Journal Mode',
        databaseSize: 'Database Size',
        databaseRecovery: 'Preserved Corrupt Database',
        notAvailable: 'None',
        exportComplete: 'The report for analysis batch #{0} was exported.',
        confirmAllVerifiedFirst: 'This will prepare every verified duplicate in the current batch for quarantine. Continue to final confirmation?',
        confirmAllVerified: 'Final confirmation: quarantine {itemCount} physical files from analysis batch {batchId}, totalling {bytes} bytes. The scheduled task will execute this operation. Continue?',
        confirmPurge: 'Permanently delete every quarantine copy that has expired (quarantined for 30 days)? This cannot be undone.',
        confirmRebuild: 'Request a rebuild of font derived data?',
        relationshipLabels: {
            identicalFileHash: 'Identical file hash', strictFaceDuplicate: 'Strict face duplicate',
            renderingAndLayoutEquivalent: 'Rendering and layout equivalent', metadataOnlyDifference: 'Metadata-only difference',
            coverageSuperset: 'Coverage superset', coverageVariant: 'Coverage variant',
            smallGlyphDifference: 'Small glyph difference', layoutOnlyDifference: 'Layout-only difference',
            hintingOnlyDifference: 'Hinting-only difference', versionConflict: 'Version conflict',
            sameIdentityContentConflict: 'Same-identity content conflict', postScriptNameConflict: 'PostScript-name conflict',
            crossNameConflict: 'Cross-name conflict', independent: 'Independent fonts', unclassifiable: 'Unclassifiable'
        },
        actionLabels: { retain: 'Retain', quarantineCandidate: 'Quarantine candidate', reportOnly: 'Report only', conflict: 'Conflict' },
        decisionLabels: ['Retained', 'Quarantine candidate'],
        verificationLabels: {
            checksums: 'Checksums', embeddingRights: 'Embedding rights', skia: 'Skia rendering',
            harfbuzz: 'HarfBuzz shaping', freetype: 'FreeType', libass: 'libass',
            layout: 'Layout', vertical: 'Vertical', color: 'Color', axes: 'Axes'
        },
        verificationStates: { Unknown: 'Cannot verify', Passed: 'Passed', Failed: 'Failed', NotApplicable: 'Not applicable' },
        embeddingStates: { Unknown: 'Cannot determine without OS/2 data', Passed: 'Unrestricted embedding', Failed: 'Not unrestricted embedding' },
        scoreComponents: { content: 'Content', version: 'Version', technical: 'Technical', names: 'Names', modified: 'Newest modification bonus' },
        analysisStatuses: ['Running', 'Complete', 'Stale', 'Failed'],
        renameStatuses: ['Pending', 'Moving', 'Temporary', 'Renamed', 'Rolling back', 'Rolled back', 'Destination occupied', 'Evidence drift', 'In use', 'Skipped', 'File I/O failed'],
        quarantineStatuses: ['Pending quarantine', 'Staged', 'Quarantined', 'Restored', 'Purged', 'Evidence changed', 'Replacement missing', 'Destination occupied', 'Verification failed', 'File I/O failed', 'Cancelled', 'Restoring', 'Copy promoted; source removal pending'],
        renameErrors: {
            'already-normalized': 'Filename already normalized',
            'destination-occupied': 'Destination occupied',
            'protected-or-not-custom': 'Protected or non-custom directory',
            'unclassifiable-or-link': 'Unclassifiable or linked file',
            'in-use': 'File in use',
            'source-missing': 'Source file missing',
            'hard-link-or-unknown-link-count': 'Hard link or unknown link count',
            'linked-path': 'Path contains a symbolic link',
            'read-only': 'Read-only directory',
            'lease-timeout-or-cancellation': 'File lease timed out or operation cancelled',
            'source-evidence-changed': 'Source evidence changed',
            'retained-replacement': 'A quarantined font still names this file as its replacement; restore or purge that font before renaming this file'
        },
        phaseLabels: { 'inventory-scan': 'Inventory scan' }
    }
};

Object.assign(i18nStrings.zh, {
    "fileNameRule": "文件名模板",
    "folderRule": "文件夹模板",
    "removeEmptyDirs": "递归移除空目录",
    "ruleSettingsIntro": "保留元数据原有大小写，扩展名自动转为小写追加。文件夹模板从所属自定义源根展开；留空保持原目录。保存设置不会移动文件。",
    "removeEmptyHelp": "仅逐级移除成功移动后留下的空祖先目录；源根、含隐藏文件及受保护目录始终保留。",
    "namingHelp": "模板占位符与示例",
    "copyDefaultRule": "复制默认规则",
    "resetDefaultRule": "重置文件名规则",
    "ruleSaved": "规则已保存，请在文件名重命名页面刷新预览。",
    "renameCurrent": "预览有效，可选择执行",
    "renameRules": "预览使用的规则",
    "originalDirectory": "原目录",
    "targetDirectory": "目标目录",
    "originalFilename": "原文件名",
    "targetFilename": "目标文件名",
    "sourceRoot": "所属源根",
    "namingEmptyValue": "空字符串",
    "directoryResults": "目录创建与空目录清理",
    "directoryStatuses": [
        "待处理",
        "完成",
        "保留",
        "警告"
    ],
    "fieldDescriptions": {
        "family": "程序选择的家族；优先完整排印名称对，再选完整传统对；集合家族去重排序并以 + 连接",
        "style": "与家族使用同一来源的样式；集合要求全部 Face 一致",
        "fullName": "Name ID 4 完整名称，无其它字段回退；集合要求一致",
        "postscript": "Name ID 6 PostScript 名，无其它字段回退；集合要求一致",
        "manufacturer": "Name ID 8 制造商；集合要求全部 Face 一致",
        "version": "可靠版本文本，如 1.004；不含 v 和分隔符；集合版本须一致，保留精度",
        "legacyFamily": "Name ID 1 传统家族，无排印记录回退",
        "legacyStyle": "Name ID 2 传统样式",
        "typographicFamily": "Name ID 16 排印家族，无传统记录回退",
        "typographicStyle": "Name ID 17 排印样式",
        "styleSuffix": "完整样式后缀 -样式；样式不可用时整体为空",
        "versionSuffix": "完整版本后缀 -v版本；版本不可用时整体为空",
        "collectionSuffix": "程序生成 -Collection 或 -MixedCollection；单字体有意为空",
        "originalName": "当前文件名主干，不含扩展名；仅显式引用时使用",
        "faceCount": "实际库存 Face 数量，十进制文本",
        "fingerprint": "规范 Face 内容或集合汇总指纹前 8 位小写十六进制；与文件 SHA-256 不同"
    },
    "namingSyntax": "模板由普通文本与 {field} 组成，字段名大小写敏感。可用 {upper(family)}、{lower(style)} 做与系统语言无关的大小写转换；不支持嵌套。只有文件夹模板的字面 / 或 \\ 建立目录层级。",
    "namingExamples": "完整名称可用 {fullName}{versionSuffix}；按制造商/家族整理可用文件夹 {manufacturer}/{family}。扩展名自动追加，无需写入模板。",
    "namingFieldUsage": "字段使用与缺失值",
    "namingFieldUsageHelp": "必要字段不可用时跳过；样式、制造商、版本等可选字段为空，后缀连同分隔符整体省略。仅由可选字段构成的空目录层会省略；非空模板全部层省略时目标是源根。程序不会编造原名回退或样式。",
    "namingCollisionRule": "默认版本与冲突后缀规则",
    "namingCollisionHelp": "默认模板让所有有可靠共同版本的文件输出 -v版本；删除 versionSuffix 可主动不输出版本。碰撞时只追加规范短指纹，仍冲突则跳过。已经占用展开目标的文件优先保留；已规范化跳过并不代表没有版本。",
    "evidenceSources": {
        "inventory-face": "库存 Face 记录",
        "inventory-file": "当前库存文件",
        "collection-summary": "集合汇总",
        "program-suffix": "程序生成后缀",
        "canonical-fingerprint": "规范内容指纹"
    },
    "ruleErrorPosition": "规则位置 {0}：{1}",
    "namingErrors": {
        "unknown-field": "未知字段",
        "unknown-function": "未知格式化操作",
        "unsupported-syntax": "不支持的模板语法",
        "invalid-format-argument": "格式化操作只接受一个文本字段",
        "nested-template-brace": "占位符内不能嵌套花括号",
        "empty-template": "文件名模板不能为空",
        "template-too-long": "模板超过 16,384 字符",
        "too-many-template-parts": "模板超过 512 个片段",
        "invalid-path-separator": "路径分隔符位置无效",
        "invalid-path-literal": "路径字面量无效",
        "empty-path-component": "目录层为空",
        "path-traversal": "禁止 . 或 .. 路径组件",
        "unclosed-template-expression": "占位符花括号未闭合",
        "unsupported-rule-version": "不支持的规则版本，请重置或编辑模板后重新生成预览",
        "missing-field": "缺少字段",
        "missing-family": "缺少同源家族",
        "blank-field": "字段仅含空白",
        "sanitized-empty": "字符净化后为空",
        "inconsistent-face-field": "各 Face 的字段值不一致",
        "unreliable-version": "版本不可靠",
        "no-faces": "没有可用的字体面",
        "invalid-fingerprint": "内容指纹不完整",
        "invalid-unicode": "无效 Unicode",
        "empty-or-unsafe-component": "结果为空或不是安全路径组件",
        "evaluation-limit-exceeded": "模板展开超过资源限制",
        "path-too-long-or-unsafe-name": "路径预算不足或截短后名称不安全",
        "fingerprint-collision": "短指纹仍冲突，无法消歧",
        "protected-or-not-custom": "受保护目录或未归属自定义源根",
        "unclassifiable-or-link": "字体不可分类或存在链接",
        "different-filesystem": "目标位于不同文件系统",
        "target-root-changed": "目标属于另一项自定义源根",
        "outside-source-root": "目标超出所属源根"
    },
    "namingIntentionalEmpty": "有意为空",
    "namingSelections": "名称选择与集合汇总",
    "selectionKinds": {
        "typographic-pair": "完整排印名称对",
        "legacy-pair": "完整传统名称对",
        "family-only": "仅家族（缺少样式）",
        "collection-summary": "集合汇总"
    },
    "missingPolicies": {
        "skip": "不可用时：引用则跳过",
        "empty": "不可用时：空字符串",
        "collection-family-required": "单字体为空；集合缺少家族时引用则跳过"
    },
    "namingFormatting": "文本格式化与路径",
    "namingDefaultLabel": "默认文件名模板",
    "namingVersionAvailable": "可靠版本",
    "renameSkipReason": "跳过原因",
    "renameUnclassifiableReason": "字体检查未通过",
    "namingFingerprintUnused": "未用于消歧"
});
Object.assign(i18nStrings.en, {
    "fileNameRule": "Filename template",
    "folderRule": "Folder template",
    "removeEmptyDirs": "Remove empty ancestor directories",
    "ruleSettingsIntro": "Metadata case is preserved. The source extension is appended in lowercase. Folder templates start at the owning custom root; blank keeps the current directory. Saving settings does not move files.",
    "removeEmptyHelp": "Remove empty ancestors only after successful moves. Source roots, directories with hidden files, and protected directories remain.",
    "namingHelp": "Template placeholders and examples",
    "copyDefaultRule": "Copy default rule",
    "resetDefaultRule": "Reset filename rule",
    "ruleSaved": "Rules saved. Refresh the filename preview before execution.",
    "renameCurrent": "Current preview; execution available",
    "renameRules": "Preview rules",
    "originalDirectory": "Original directory",
    "targetDirectory": "Target directory",
    "originalFilename": "Original filename",
    "targetFilename": "Target filename",
    "sourceRoot": "Owning source root",
    "namingEmptyValue": "Empty string",
    "directoryResults": "Directory creation and empty-directory cleanup",
    "directoryStatuses": [
        "Pending",
        "Completed",
        "Retained",
        "Warning"
    ],
    "fieldDescriptions": {
        "family": "Selected family: complete typographic pair, then complete legacy pair; collection families are sorted, deduplicated and joined with +",
        "style": "Style from the same source as the family; every collection Face must agree",
        "fullName": "Name ID 4 full name, without fallback; collection Faces must agree",
        "postscript": "Name ID 6 PostScript name, without fallback; collection Faces must agree",
        "manufacturer": "Name ID 8 manufacturer; all collection Faces must agree",
        "version": "Reliable version text, e.g. 1.004; excludes v and separators; all Faces must agree, preserving precision",
        "legacyFamily": "Name ID 1 legacy family, without typographic fallback",
        "legacyStyle": "Name ID 2 legacy style",
        "typographicFamily": "Name ID 16 typographic family, without legacy fallback",
        "typographicStyle": "Name ID 17 typographic style",
        "styleSuffix": "Complete -style suffix; empty when style is unavailable",
        "versionSuffix": "Complete -vVersion suffix; empty when version is unavailable",
        "collectionSuffix": "Automatic -Collection or -MixedCollection; intentionally empty for single fonts",
        "originalName": "Current filename stem, without extension; used only when explicitly referenced",
        "faceCount": "Actual inventory Face count as decimal text",
        "fingerprint": "First eight lowercase canonical Face or collection fingerprint digits; distinct from file SHA-256"
    },
    "namingSyntax": "Combine literal text with {field}; field names are case-sensitive. Use {upper(family)} or {lower(style)} for invariant case formatting; nesting is unsupported. Only literal / or \\ in a folder template creates directory levels.",
    "namingExamples": "Use {fullName}{versionSuffix} for a full name, or {manufacturer}/{family} for folders. The extension is automatic and does not belong in the template.",
    "namingFieldUsage": "Fields and missing values",
    "namingFieldUsageHelp": "Unavailable required fields cause a skip. Optional style, manufacturer and version fields are empty; suffixes omit their separators too. Empty folder layers made entirely of optional fields are omitted. If every configured layer is omitted, the target is the source root. Names and styles are never invented.",
    "namingCollisionRule": "Default version and collision suffix rules",
    "namingCollisionHelp": "The default includes -vVersion for every reliable shared version. Remove versionSuffix to omit it. Collisions add only a short canonical fingerprint; unresolved collisions are skipped. A file already owning the expanded target is retained first. An already-normalized skip does not mean the font has no version.",
    "evidenceSources": {
        "inventory-face": "Saved Face record",
        "inventory-file": "Current inventory file",
        "collection-summary": "Collection summary",
        "program-suffix": "Automatic suffix",
        "canonical-fingerprint": "Canonical content fingerprint"
    },
    "ruleErrorPosition": "Rule character {0}: {1}",
    "namingErrors": {
        "unknown-field": "Unknown field",
        "unknown-function": "Unknown formatting operation",
        "unsupported-syntax": "Unsupported template syntax",
        "invalid-format-argument": "Formatting accepts one text field",
        "nested-template-brace": "Nested placeholder brace",
        "empty-template": "Filename template is empty",
        "template-too-long": "Template exceeds 16,384 characters",
        "too-many-template-parts": "Template exceeds 512 parts",
        "invalid-path-separator": "Invalid path separator",
        "invalid-path-literal": "Invalid path literal",
        "empty-path-component": "Empty directory layer",
        "path-traversal": "Path traversal",
        "unclosed-template-expression": "Unclosed placeholder",
        "unsupported-rule-version": "Unsupported rule version; reset or edit the template and refresh the preview",
        "missing-field": "Missing field",
        "missing-family": "Missing matching family",
        "blank-field": "Blank field",
        "sanitized-empty": "Empty after sanitizing",
        "inconsistent-face-field": "Inconsistent face field",
        "unreliable-version": "Unreliable version",
        "no-faces": "No usable Faces",
        "invalid-fingerprint": "Incomplete content fingerprint",
        "invalid-unicode": "Invalid Unicode",
        "empty-or-unsafe-component": "Empty or unsafe component",
        "evaluation-limit-exceeded": "Template expansion exceeds resource limits",
        "path-too-long-or-unsafe-name": "Path budget exceeded or unsafe truncated name",
        "fingerprint-collision": "Short fingerprint collision cannot be resolved",
        "protected-or-not-custom": "Protected or not custom",
        "unclassifiable-or-link": "Unclassifiable or link",
        "different-filesystem": "Different filesystem",
        "target-root-changed": "Target root changed",
        "outside-source-root": "Outside source root"
    },
    "namingIntentionalEmpty": "Intentionally empty",
    "namingSelections": "Name selection and collection summary",
    "selectionKinds": {
        "typographic-pair": "Complete typographic pair",
        "legacy-pair": "Complete legacy pair",
        "family-only": "Family only (missing style)",
        "collection-summary": "Collection summary"
    },
    "missingPolicies": {
        "skip": "Unavailable: skip when referenced",
        "empty": "Unavailable: empty string",
        "collection-family-required": "Empty for single fonts; missing collection family blocks references"
    },
    "namingFormatting": "Text formatting and paths",
    "namingDefaultLabel": "Default filename template",
    "namingVersionAvailable": "Reliable version",
    "renameSkipReason": "Skip reason",
    "renameUnclassifiableReason": "Font inspection failed",
    "namingFingerprintUnused": "Not used for disambiguation"
});

// The server never returns more rows per page than FontPageLimits.MaximumPageSize, so page math uses the same bound.
var maximumFontPageSize = 200;

// An accepted operation is read again after this delay, which doubles after each read up to the longest delay.
var firstOperationPollDelay = 1500;
var longestOperationPollDelay = 15000;
// A watched operation that cannot be read this many times in a row stops being followed.
var operationPollFailureLimit = 5;
// These failure codes carry the operating system's own message after the code, which is kept beside the translation.
var detailedFailureCodes = ['io-failure', 'unsafe-file', 'unsafe-directory', 'directory-create-failed', 'directory-remove-failed'];
var shownOperationCount = 5;

// Each page element gets its own controller and state; see the default export at the end of this file.
var fontManagementPages = new WeakMap();

function createFontManagementPage(view) {
    function query(selector) {
        return view.querySelector(selector);
    }

    function queryAll(selector) {
        return view.querySelectorAll(selector);
    }

    var fontManagementState = {
        locale: 'en',
        activeView: 'overview',
        pageSize: 50,
        analysisBatchId: null,
        analysisBatch: null,
        // Set when the administrator picked an older batch; otherwise the report follows the latest one.
        analysisBatchPicked: false,
        latestAnalysisId: null,
        analysisLoadId: 0,
        overviewLoadId: 0,
        reportPage: 1,
        reportTotal: 0,
        reportLoadId: 0,
        // Filters as they were when Apply was last pressed; paging keeps using them until the next Apply.
        reportFilters: { relationship: '', unclassifiable: '', directory: '', technology: '', action: '' },
        selectedFileIds: new Set(),
        quarantineInFlight: false,
        quarantinePage: 1,
        quarantineTotal: 0,
        quarantineStatus: 'quarantined',
        quarantineLoadId: 0,
        quarantineSelections: new Map(),
        renameItemPage: 1,
        renameItemTotal: 0,
        renameFileIds: new Set(),
        renameContext: null,
        renameStatus: "pending",
        renameRows: [],
        renameCurrent: false,
        renameLoadId: 0,
        renameReadAbort: null,
        renamePollTimer: null,
        renamePollFailures: 0,
        renameStalePollUntil: 0,
        renameCandidateState: null,
        renameCanRefresh: true,
        renameRefreshKey: null,
        renameRefreshInFlight: false,
        missingPage: 1,
        missingTotal: 0,
        missingLoadId: 0,
        missingPollTimer: null,
        missingPollFailures: 0,
        pageHidden: false,
        namingDefault: null,
        namingFields: []
    };
    // Accepted operations this page is waiting for, by request id; each one polls on its own timer.
    var operationWatches = new Map();
    var operationLines = new Map();
    var operationNotice = '';
    // Retrying the same request reuses its idempotency key, so the server records it once.
    var operationKeys = new Map();
    // Reads in flight are cancelled when the page is hidden or destroyed.
    var pageReads = new AbortController();
    var pageShown = false;
    var pageDestroyed = false;
    var pageLifetime = new AbortController();

    function currentStrings() {
        return i18nStrings[fontManagementState.locale] || i18nStrings.en;
    }

    function formatText(template) {
        var args = Array.prototype.slice.call(arguments, 1);
        return String(template || '').replace(/\{(\d+)\}/g, function (match, index) {
            return args[Number(index)] === undefined ? match : String(args[Number(index)]);
        });
    }

    function formatNamedText(template, values) {
        return String(template || '').replace(/\{([a-zA-Z]+)\}/g, function (match, name) {
            return values[name] === undefined ? match : String(values[name]);
        });
    }

    function clearElement(element) {
        while (element && element.firstChild) {
            element.removeChild(element.firstChild);
        }
    }

    // Live regions announce every write, so unchanged text is left alone.
    function setElementText(elementOrSelector, value) {
        var element = typeof elementOrSelector === 'string' ? query(elementOrSelector) : elementOrSelector;
        var text = value === null || value === undefined ? '' : String(value);
        if (element && element.textContent !== text) {
            element.textContent = text;
        }
    }

    function setViewState(selector, kind, message) {
        var element = query(selector);
        if (!element) return;
        var className = 'fontManagementState fontManagementState-' + kind;
        if (element.className !== className) element.className = className;
        setElementText(element, message || '');
    }

    function labelled(label, value) {
        return label + currentStrings().labelSeparator + value;
    }

    function appendElement(parent, tagName, className, text) {
        var element = document.createElement(tagName);
        if (className) element.className = className;
        if (text !== undefined) element.textContent = text;
        parent.appendChild(element);
        return element;
    }

    function createTextCell(row, value) {
        return appendElement(row, 'td', '', value === null || value === undefined ? '' : String(value));
    }

    // A variant such as 'primary', 'status' or 'wide' adds the matching fontMetricCard-- class.
    function appendDefinition(list, label, value, variant) {
        var card = appendElement(list, 'div', 'fontMetricCard' + (variant ? ' fontMetricCard--' + variant : ''));
        appendElement(card, 'dt', '', label);
        return appendElement(card, 'dd', '', value === null || value === undefined ? '' : String(value));
    }

    function appendDetail(parent, label, value) {
        var item = appendElement(parent, 'div', 'fontDetailItem');
        appendElement(item, 'span', 'fontDetailLabel', label);
        appendElement(item, 'span', 'fontDetailValue', value === null || value === undefined || value === '' ? currentStrings().notAvailable : String(value));
    }

    function appendPath(parent, label, path) {
        var block = appendElement(parent, 'div', 'fontPathBlock');
        appendElement(block, 'span', 'fontPathLabel', label);
        appendElement(block, 'span', 'fontPathName', String(path || '').split(/[\\/]/).pop() || currentStrings().notAvailable);
        appendElement(block, 'span', 'fontPathFull', path || currentStrings().notAvailable);
    }

    function appendBadge(parent, label, caution, success) {
        appendElement(parent, 'span', 'fontBadge' + (caution ? ' fontBadge--caution' : success ? ' fontBadge--success' : ''), label);
    }

    function appendDisclosure(parent, summary, className) {
        var details = appendElement(parent, 'details', className);
        appendElement(details, 'summary', '', summary);
        return details;
    }

    function onFirstOpen(details, load) {
        details.addEventListener('toggle', function () {
            if (!details.open || details.dataset.loaded) return;
            details.dataset.loaded = 'true';
            load();
        });
    }

    // Jellyfin's theme highlights the current tab by this class; aria-selected alone leaves every tab looking the same.
    function setTabSelected(button, selected) {
        button.setAttribute('aria-selected', selected ? 'true' : 'false');
        var classes = String(button.className || '').split(/\s+/).filter(function (name) {
            return name && name !== 'emby-tab-button-active';
        });
        if (selected) classes.push('emby-tab-button-active');
        button.className = classes.join(' ');
    }

    function localizedValue(value, labels, numericNames) {
        var raw = typeof value === 'number' ? (numericNames && numericNames[value]) : value;
        if (raw === null || raw === undefined || raw === '') return currentStrings().notAvailable;
        var key = String(raw);
        key = key.charAt(0).toLowerCase() + key.slice(1);
        return labels[key] || String(raw);
    }

    var relationshipNames = ['', 'IdenticalFileHash', 'StrictFaceDuplicate', 'RenderingAndLayoutEquivalent', 'MetadataOnlyDifference', 'CoverageSuperset', 'CoverageVariant', 'SmallGlyphDifference', 'LayoutOnlyDifference', 'HintingOnlyDifference', 'VersionConflict', 'SameIdentityContentConflict', 'PostScriptNameConflict', 'CrossNameConflict', 'Independent'];

    function relationshipName(value) {
        return localizedValue(value, currentStrings().relationshipLabels, relationshipNames);
    }

    function actionName(value) {
        return localizedValue(value, currentStrings().actionLabels, ['Retain', 'QuarantineCandidate', 'ReportOnly', 'Conflict']);
    }

    function reportKindKey(value) {
        var raw = typeof value === 'number' ? relationshipNames[value] : value;
        return raw ? String(raw).charAt(0).toLowerCase() + String(raw).slice(1) : 'unclassifiable';
    }

    function semanticDifferenceName(value) {
        return currentStrings().semanticDifferenceLabels[reportKindKey(value)] || relationshipName(value);
    }

    function faceFieldDifferences(left, right) {
        if (!left || !right) return [];
        var strings = currentStrings();
        return [
            [strings.familyLabel, left.family, right.family],
            [strings.styleLabel, left.style, right.style],
            [strings.weightLabel, left.weight, right.weight],
            [strings.widthLabel, left.width, right.width],
            [strings.italicLabel, left.italic, right.italic],
            [strings.postScriptLabel, left.postScriptName, right.postScriptName]
        ].filter(function (field) { return field[1] !== field[2]; }).map(function (field) {
            return [field[0],
                (typeof field[1] === 'boolean' ? (field[1] ? strings.yesValue : strings.noValue) : field[1] ?? strings.notAvailable)
                + ' ↔ ' +
                (typeof field[2] === 'boolean' ? (field[2] ? strings.yesValue : strings.noValue) : field[2] ?? strings.notAvailable)];
        });
    }

    function summarizeVersion(value) {
        var version = String(value || currentStrings().notAvailable).split(';')[0].trim();
        return version.length > 48 ? version.slice(0, 47) + '…' : version;
    }

    function formatDiagnostic(value) {
        if (!value || fontManagementState.locale !== 'zh') return value;
        var mappingMismatch = /^U\+([0-9A-F]+): Skia glyph (\d+) differs from OpenType cmap glyph (\d+)\.$/.exec(value);
        if (mappingMismatch)
            return '字符 U+' + mappingMismatch[1] + '：Skia 字形编号 ' + mappingMismatch[2] + ' 与 OpenType cmap 的 ' + mappingMismatch[3] + ' 不一致。';
        var variationMismatch = /^U\+([0-9A-F]+) variation selector U\+([0-9A-F]+): glyph (\d+) is outside the Skia glyph range\.$/.exec(value);
        if (variationMismatch)
            return '字符 U+' + variationMismatch[1] + ' 的变体选择符 U+' + variationMismatch[2] + '：字形编号 ' + variationMismatch[3] + ' 超出 Skia 字形范围。';
        var outlineError = /^TrueType outline parsing failed: Glyph (\d+): Nonzero unparsed glyph bytes\.$/.exec(value);
        if (outlineError)
            return 'TrueType 轮廓解析失败：字形 ' + outlineError[1] + ' 含有未解析的非零字节。';
        var unsupportedCmap = /^Unicode cmap format (\d+) is unsupported\.$/.exec(value);
        if (unsupportedCmap)
            return '暂不支持 Unicode cmap 格式 ' + unsupportedCmap[1] + '。';
        var verificationError = /^(Load|Functional) verification (?:failed|incomplete): (.+)\.$/.exec(value);
        if (verificationError)
            return (verificationError[1] === 'Load' ? '加载校验未通过：' : '功能校验未完整通过：') + verificationError[2].split(', ').map(function (outcome) {
                var parts = outcome.split('=');
                return (currentStrings().verificationLabels[parts[0]] || parts[0]) + '（' + verificationStatusText(parts[0], parts[1]) + '）';
            }).join('、') + '。';
        return ({
            'Skia could not open this Face.': 'Skia 无法加载该字体面。',
            'OpenType cmap mappings are incomplete or unsupported.': 'OpenType cmap 字符映射不完整或格式暂不支持。',
            'Complete semantic parsing could not be verified.': '语义解析未完成，无法安全比较。',
            'The published strict Face fingerprint differs from the current font content.': '当前字体内容与库存发布时的严格指纹不一致。',
            'Physical file evidence changed after inventory publication.': '字体文件在库存发布后发生了变化。',
            'No valid encoded Unicode coverage could be proven from cmap.': '未能从 cmap 证明有效的 Unicode 字符覆盖。',
            'Only legacy cmap encoding records are present; no Unicode mapping can be proven.': '只有旧式 cmap 编码记录，无法证明 Unicode 字符映射。',
            'Unicode cmap has no valid nonzero glyph mappings.': 'Unicode cmap 中没有有效的非零字形映射。',
            'A Unicode cmap record points outside the table.': 'Unicode cmap 记录指向表格范围之外。',
            'The cmap format 4 glyph array reference lies outside the cmap table or past 64 KiB of its subtable.': 'cmap 格式 4 的字形引用超出 cmap 表，或超出子表起始后的 64 KiB。',
            'The cmap format 4 arrays range lies outside its OpenType table.': 'cmap 格式 4 的数据数组超出 OpenType 表格范围。'
        })[value] || value;
    }

    function renderPairSummary(card, item) {
        var pair = item.pairEvidence;
        if (!pair || (!item.isUnclassifiable && actionName(item.action) !== currentStrings().actionLabels.conflict)) return;
        var strings = currentStrings();
        var summary = appendElement(card, 'div', 'fontDetailGrid fontPairSummary');
        [pair.leftFace, pair.rightFace].forEach(function (face, index) {
            if (!face) return;
            appendDetail(summary, formatText(strings.pairFace, index + 1, face.faceId),
                [face.family, face.style, face.weight ? strings.weightLabel + ' ' + face.weight : '', face.italic ? strings.italicLabel : ''].filter(Boolean).join(' · '));
        });
        if (pair.sharedNames && pair.sharedNames.length)
            appendDetail(summary, strings.sharedNamesLabel, pair.sharedNames.slice(0, 3).join(' · ') + (pair.sharedNames.length > 3 ? ' +' + (pair.sharedNames.length - 3) : ''));
        var fieldDifferences = faceFieldDifferences(pair.leftFace, pair.rightFace);
        fieldDifferences.slice(0, 4).forEach(function (field) { appendDetail(summary, field[0], field[1]); });
        if (fieldDifferences.length > 4)
            appendDetail(summary, strings.differenceTypes, formatText(strings.moreFieldDifferences, fieldDifferences.length - 4));
        if (pair.leftFace && pair.rightFace && pair.leftFace.version !== pair.rightFace.version)
            appendDetail(summary, strings.versionLabel,
                summarizeVersion(pair.leftFace.version) + ' ↔ ' + summarizeVersion(pair.rightFace.version));
        if (pair.leftFace && pair.rightFace && pair.leftFace.strictFingerprint !== pair.rightFace.strictFingerprint)
            appendDetail(summary, strings.digestLabel, pair.leftFace.strictFingerprint.slice(0, 16) + '… ↔ ' + pair.rightFace.strictFingerprint.slice(0, 16) + '…');
        var contentAreas = (pair.differenceTypes || []).filter(function (value) { return !!strings.semanticDifferenceLabels[reportKindKey(value)]; });
        if (contentAreas.length) appendDetail(summary, strings.differenceTypes, contentAreas.map(semanticDifferenceName).join(' · '));
        var diagnostics = [pair.leftDiagnostic, pair.rightDiagnostic].filter(Boolean).map(formatDiagnostic).filter(function (value, index, values) { return values.indexOf(value) === index; });
        if (diagnostics.length) appendDetail(summary, strings.diagnosticLabel, diagnostics.join(' · '));
        if (item.isUnclassifiable && !diagnostics.length) appendDetail(summary, strings.diagnosticLabel, strings.missingDiagnosticHint);
        var distinctStyle = pair.leftFace && pair.rightFace && (pair.leftFace.style !== pair.rightFace.style || pair.leftFace.weight !== pair.rightFace.weight || pair.leftFace.italic !== pair.rightFace.italic);
        var guidance = strings.conflictGuidance[item.isUnclassifiable ? (distinctStyle ? 'unclassifiableDifferentStyle' : 'unclassifiable') : reportKindKey(item.relationshipKind)];
        if (guidance) {
            appendElement(card, 'p', 'fontPairGuidance', labelled(strings.handlingAdvice, guidance));
        }
    }

    function phaseName(value) {
        return currentStrings().phaseLabels[value] || value || currentStrings().notAvailable;
    }

    // Numbers and dates follow the page language rather than the browser's own locale.
    function localeTag() {
        return fontManagementState.locale === 'zh' ? 'zh-CN' : 'en-US';
    }

    function formatNumber(value) {
        return Number(value || 0).toLocaleString(localeTag());
    }

    function formatDuration(value) {
        var match = /^(?:(\d+)\.)?(\d{1,2}):(\d{2}):(\d{2})(?:\.(\d+))?$/.exec(String(value || ''));
        if (!match) return value || currentStrings().notAvailable;
        var seconds = Number(match[1] || 0) * 86400 + Number(match[2]) * 3600 + Number(match[3]) * 60 + Number(match[4]);
        if (seconds < 60) return (seconds + Number('0.' + (match[5] || '0'))).toFixed(1) + (fontManagementState.locale === 'zh' ? ' 秒' : ' s');
        var minutes = Math.floor(seconds / 60);
        return fontManagementState.locale === 'zh'
            ? (minutes >= 60 ? Math.floor(minutes / 60) + ' 小时 ' : '') + (minutes % 60) + ' 分 ' + (seconds % 60) + ' 秒'
            : (minutes >= 60 ? Math.floor(minutes / 60) + ' h ' : '') + (minutes % 60) + ' min ' + (seconds % 60) + ' s';
    }

    function getFontUrl(path, query) {
        return ApiClient.getUrl('AssSubsetter/Fonts/' + path, query || {});
    }

    function normalizeFontResponse(value) {
        if (Array.isArray(value)) {
            return value.map(normalizeFontResponse);
        }

        if (value === null || typeof value !== 'object') {
            return value;
        }

        var normalized = {};
        Object.keys(value).forEach(function (key) {
            var normalizedKey = key.charAt(0).toLowerCase() + key.slice(1);
            normalized[normalizedKey] = normalizeFontResponse(value[key]);
        });
        return normalized;
    }

    // Reads use fetch rather than ApiClient.getJSON: jellyfin-apiclient rejects a failed getJSON with the Response
    // itself (src/apiClient.js, fetch), which has no message, so the server's error text would be lost.
    function getFontJson(path, query) {
        return authenticatedFetch(path, {
            method: 'GET',
            headers: { Accept: 'application/json' },
            signal: pageReads.signal
        }, query).then(readResponseJson);
    }

    function authenticatedFetch(path, options, query) {
        var requestOptions = Object.assign({ credentials: 'same-origin' }, options || {});
        var headers = new Headers(requestOptions.headers || {});
        var token = typeof ApiClient.accessToken === 'function' ? ApiClient.accessToken() : null;
        if (token) {
            headers.set('Authorization', 'MediaBrowser Token="' + token + '"');
        }
        requestOptions.headers = headers;
        return window.fetch(getFontUrl(path, query), requestOptions);
    }

    function readResponseJson(response) {
        return response.json().catch(function () { return {}; }).then(function (body) {
            body = normalizeFontResponse(body);
            if (!response.ok) {
                var error = new Error((body && body.error) || response.statusText || String(response.status));
                error.status = response.status;
                error.code = body && body.code ? String(body.code) : null;
                error.fileIds = body && Array.isArray(body.fileIds) ? body.fileIds : null;
                throw error;
            }

            return body;
        });
    }

    function postFontJson(path, body) {
        return authenticatedFetch(path, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body)
        }).then(readResponseJson);
    }

    function isAbortError(error) {
        return !!error && error.name === 'AbortError';
    }

    // Prefers the translation of the server's stable error code over its English text.
    function errorMessage(error) {
        if (!error) return '';
        var translated = error.code ? currentStrings().serverErrors[error.code] : null;
        if (translated) return translated;
        if (error.message) return error.message;
        // ApiClient calls such as updatePluginConfiguration reject with the failed Response itself.
        if (error.status) return error.status + (error.statusText ? ' ' + error.statusText : '');
        return String(error);
    }

    // Server failures start with a stable code, such as file-in-use, followed by English detail. A known code is
    // translated; the detail is kept only when it is the operating system's own message.
    function failureText(error) {
        var text = String(error || '');
        var match = /^([a-z]+(?:-[a-z]+)*):\s*/.exec(text);
        var translated = match ? currentStrings().failureCodes[match[1]] : null;
        if (!translated) return text;
        var detail = text.slice(match[0].length).trim();
        return detailedFailureCodes.indexOf(match[1]) >= 0 && detail ? labelled(translated, detail) : translated;
    }

    function createIdempotencyKey() {
        if (window.crypto && typeof window.crypto.randomUUID === 'function') {
            return window.crypto.randomUUID();
        }

        return 'font-management-' + Date.now() + '-' + Math.random().toString(16).slice(2);
    }

    function enumName(value, names) {
        return typeof value === 'number' && names[value] ? names[value] : String(value === null || value === undefined ? '' : value);
    }

    function localizedEnumName(value, rawNames, labels) {
        var index = typeof value === 'number' ? value : rawNames.indexOf(value);
        return index >= 0 && labels[index] ? labels[index] : enumName(value, rawNames);
    }

    var verificationStatusNames = ['Unknown', 'Passed', 'Failed', 'NotApplicable'];

    function verificationStatusText(key, value) {
        var status = enumName(value, verificationStatusNames);
        var strings = currentStrings();
        var labels = key === 'embeddingRights' ? strings.embeddingStates : strings.verificationStates;
        return labels[status] || status;
    }

    function decisionName(value) {
        return enumName(value, ['Retained', 'QuarantineCandidate']);
    }

    // Translates by the reason code; a report written by another version may carry text without a known code.
    function localizeRetentionReason(reason) {
        var strings = currentStrings();
        if (!reason) return strings.notAvailable;
        var label = reason.code ? strings.retentionReasons[reason.code] : null;
        return label ? formatText(label, reason.replacementFileId) : (reason.text || strings.notAvailable);
    }

    function localizeCollectionImpact(impacts) {
        return (impacts || []).map(function (impact) {
            return formatText(currentStrings().collectionImpactText, impact.fileId, impact.faceCount, impact.otherFaceCount);
        }).join(' ');
    }

    function operationStatus(value) {
        return enumName(value, ['Pending', 'Running', 'Complete', 'Failed', 'Cancelled']);
    }

    function isTerminalOperation(value) {
        var status = operationStatus(value);
        return status === 'Complete' || status === 'Failed' || status === 'Cancelled';
    }

    function renderOperationStatus() {
        var lines = Array.from(operationLines.keys()).sort(function (left, right) { return right - left; })
            .map(function (id) { return operationLines.get(id); });
        setElementText('#FontOperationStatus', [operationNotice].concat(lines).filter(Boolean).join('\n'));
    }

    function setOperationNotice(message) {
        operationNotice = message || '';
        renderOperationStatus();
    }

    function showOperation(operation) {
        var strings = currentStrings();
        var status = operationStatus(operation.status);
        operationLines.set(operation.id, operation.error
            ? formatText(strings.operationFailed, operation.id, status, failureText(operation.error))
            : formatText(strings.operationStatus, operation.id, status));
        Array.from(operationLines.keys()).sort(function (left, right) { return right - left; }).slice(shownOperationCount).forEach(function (id) {
            operationLines.delete(id);
        });
        renderOperationStatus();
    }

    // Each accepted operation polls on its own timer, so queuing one never stops another from being followed.
    // Resolves with the finished operation, or with its last known state when it can no longer be read.
    function pollOperation(operation) {
        showOperation(operation);
        if (isTerminalOperation(operation.status)) {
            return Promise.resolve(operation);
        }

        var watch = operationWatches.get(operation.id);
        if (!watch) {
            watch = { operation: operation, timer: null, delay: firstOperationPollDelay, waiters: [] };
            operationWatches.set(operation.id, watch);
            scheduleOperationPoll(watch);
        }

        return new Promise(function (resolve) {
            watch.waiters.push(resolve);
        });
    }

    function scheduleOperationPoll(watch) {
        if (watch.timer !== null || fontManagementState.pageHidden || pageDestroyed) return;
        watch.timer = window.setTimeout(function () {
            watch.timer = null;
            return readWatchedOperation(watch);
        }, watch.delay);
    }

    function readWatchedOperation(watch) {
        var id = watch.operation.id;
        return getFontJson('operations/' + id).then(function (current) {
            if (operationWatches.get(id) !== watch) return;
            watch.operation = current;
            watch.failures = 0;
            showOperation(current);
            if (isTerminalOperation(current.status)) {
                finishOperationWatch(watch);
                return;
            }

            watch.delay = Math.min(watch.delay * 2, longestOperationPollDelay);
            scheduleOperationPoll(watch);
        }).catch(function (error) {
            if (isAbortError(error) || operationWatches.get(id) !== watch) return;
            // A failed read, such as a server restart or a dropped connection, is retried on the same backoff; only
            // repeated failures stop following the operation, which keeps running on the server either way.
            watch.failures = (watch.failures || 0) + 1;
            if (watch.failures < operationPollFailureLimit) {
                watch.delay = Math.min(watch.delay * 2, longestOperationPollDelay);
                scheduleOperationPoll(watch);
                return;
            }

            setOperationNotice(formatText(currentStrings().operationPollFailed, id, errorMessage(error)));
            finishOperationWatch(watch);
        });
    }

    function finishOperationWatch(watch) {
        operationWatches.delete(watch.operation.id);
        watch.waiters.forEach(function (resolve) { resolve(watch.operation); });
    }

    function pauseOperationPolls() {
        operationWatches.forEach(function (watch) {
            if (watch.timer !== null) window.clearTimeout(watch.timer);
            watch.timer = null;
        });
    }

    function resumeOperationPolls() {
        operationWatches.forEach(function (watch) {
            watch.delay = firstOperationPollDelay;
            scheduleOperationPoll(watch);
        });
    }

    // Shows work this page did not queue: before it opened, in another tab, or the analysis that follows moved fonts.
    function loadActiveOperations() {
        return getFontJson('operations/active').then(function (operations) {
            (operations || []).forEach(function (operation) {
                if (!operationWatches.has(operation.id)) pollOperation(operation);
            });
        }).catch(function (error) {
            if (!isAbortError(error)) setOperationNotice(formatText(currentStrings().errorState, errorMessage(error)));
        });
    }

    function operationSignature(path, body) {
        return path + ' ' + JSON.stringify(body);
    }

    // The same request keeps its idempotency key until the server accepts it, so a retry after a lost response
    // or a second click is recorded once; a different selection is a different request with its own key.
    function operationKey(path, body) {
        var signature = operationSignature(path, body);
        if (!operationKeys.has(signature)) operationKeys.set(signature, createIdempotencyKey());
        return operationKeys.get(signature);
    }

    // Queues durable work and follows it; resolves with the operation, or with null when the request was not accepted.
    // A rejected callback may handle the refusal and return the notice to show instead of the server's message.
    function queueOperation(path, body, accepted, rejected) {
        var request = Object.assign({}, body, { idempotencyKey: operationKey(path, body) });
        setOperationNotice('');
        return postFontJson(path, request).then(function (operation) {
            operationKeys.delete(operationSignature(path, body));
            if (accepted) accepted(operation);
            return pollOperation(operation);
        }).catch(function (error) {
            var notice = rejected ? rejected(error) : null;
            setOperationNotice(notice || formatText(currentStrings().operationError, errorMessage(error)));
            return null;
        });
    }

    // Each request names one maintenance batch, so a selection across batches is queued batch by batch, stopping at the
    // first one the server refuses.
    function queueByBatch(path, items) {
        var byBatch = new Map();
        items.forEach(function (item) {
            if (!byBatch.has(item.batchId)) byBatch.set(item.batchId, []);
            byBatch.get(item.batchId).push(item.fileId);
        });
        function ascending(left, right) { return left - right; }
        return Array.from(byBatch.keys()).sort(ascending).reduce(function (pending, batchId) {
            return pending.then(function (previous) {
                return previous === null ? null : queueOperation(path, { batchId: batchId, selectedFileIds: byBatch.get(batchId).sort(ascending) });
            });
        }, Promise.resolve(true));
    }

    function formatDate(value) {
        if (!value) return currentStrings().notAvailable;
        var date = new Date(value);
        return isNaN(date.getTime()) ? String(value) : date.toLocaleString(localeTag());
    }

    function formatBytes(value) {
        var bytes = Number(value || 0);
        if (bytes < 1024) return bytes + ' B';
        if (bytes < 1048576) return (bytes / 1024).toFixed(1) + ' KiB';
        if (bytes < 1073741824) return (bytes / 1048576).toFixed(1) + ' MiB';
        return (bytes / 1073741824).toFixed(1) + ' GiB';
    }

    function fontPageSize() {
        return Math.min(maximumFontPageSize, fontManagementState.pageSize);
    }

    function pageCount(total) {
        return Math.max(1, Math.ceil(total / fontPageSize()));
    }

    function renderPageStatus(selector, page, total) {
        var strings = currentStrings();
        setElementText(selector, formatText(strings.pageStatus, page, formatNumber(total)));
        var select = query(selector.replace('PageStatus', 'PageSelect'));
        var count = pageCount(total);
        clearElement(select);
        for (var number = 1; number <= count; number++) {
            var option = appendElement(select, 'option');
            option.value = String(number);
            option.textContent = formatText(strings.pageNumber, number);
        }
        select.value = String(page);
        select.disabled = count <= 1;
    }

    // Each paged list keeps its page and total in fontManagementState and has #<prefix>PageStatus, #<prefix>PageSelect,
    // #<prefix>PreviousPage and #<prefix>NextPage controls.
    var fontPagers = {
        report: { prefix: 'Report', page: 'reportPage', total: 'reportTotal' },
        quarantine: { prefix: 'Quarantine', page: 'quarantinePage', total: 'quarantineTotal' },
        renameItems: { prefix: 'RenameItems', page: 'renameItemPage', total: 'renameItemTotal' },
        missing: { prefix: 'Missing', page: 'missingPage', total: 'missingTotal' }
    };

    function hasNextPage(pager) {
        return fontManagementState[pager.page] * fontPageSize() < fontManagementState[pager.total];
    }

    function renderPager(pager, displayedPage) {
        var page = fontManagementState[pager.page];
        renderPageStatus('#' + pager.prefix + 'PageStatus', displayedPage || page, fontManagementState[pager.total]);
        query('#' + pager.prefix + 'PreviousPage').disabled = page <= 1;
        query('#' + pager.prefix + 'NextPage').disabled = !hasNextPage(pager);
    }

    function bindPager(pager, load) {
        function showPage(page) {
            fontManagementState[pager.page] = page;
            return load();
        }

        query('#' + pager.prefix + 'PageSelect').addEventListener('change', function (event) {
            var page = Number(event.target.value);
            if (!Number.isInteger(page) || page < 1 || page > pageCount(fontManagementState[pager.total]) || page === fontManagementState[pager.page]) return;
            return showPage(page);
        });
        query('#' + pager.prefix + 'PreviousPage').addEventListener('click', function () {
            if (fontManagementState[pager.page] > 1) return showPage(fontManagementState[pager.page] - 1);
        });
        query('#' + pager.prefix + 'NextPage').addEventListener('click', function () {
            if (hasNextPage(pager)) return showPage(fontManagementState[pager.page] + 1);
        });
    }

    function loadFontOverview() {
        var strings = currentStrings();
        var loadId = ++fontManagementState.overviewLoadId;
        setViewState('#FontOverviewState', 'loading', strings.loadingState);
        return getFontJson('overview').then(function (overview) {
            if (loadId !== fontManagementState.overviewLoadId) return overview;
            var list = query('#FontOverviewValues');
            clearElement(list);
            // What can be cleaned up and whether the analysis still holds come first; inventory sizes next; the
            // generation and batch numbers that identify the published results last.
            var primary = appendMetricGroup(list, 'fontMetricGrid fontMetricGrid--primary');
            var inventory = appendMetricGroup(list, 'fontMetricGrid fontMetricGrid--inventory');
            var identifiers = appendMetricGroup(list, 'fontMetricGrid fontMetricGrid--minor');
            appendDefinition(primary, strings.overviewEligible, formatNumber(overview.eligibleQuarantineCount), 'primary');
            appendDefinition(primary, strings.overviewBytes, formatBytes(overview.reclaimableBytes), 'primary');
            if (overview.latestAnalysis) {
                var current = overview.latestAnalysis.isCurrent === true;
                var validity = appendDefinition(primary, strings.overviewAnalysisValidity, '', 'status');
                appendBadge(validity, current ? strings.analysisCurrent : strings.analysisStale, !current, current);
                var validityReasons = analysisValidityReasons(overview.latestAnalysis);
                if (validityReasons) {
                    appendElement(validity, 'span', 'fontMetricNote', validityReasons);
                }
            }
            appendDefinition(inventory, strings.overviewFiles, formatNumber(overview.publishedFileCount));
            appendDefinition(inventory, strings.overviewFaces, formatNumber(overview.publishedFaceCount));
            appendDefinition(inventory, strings.overviewGroups, formatNumber(overview.latestAnalysis ? overview.latestAnalysis.groupCount : 0));
            appendDefinition(inventory, strings.overviewCandidates, formatNumber(overview.latestAnalysis ? overview.latestAnalysis.candidateCount : 0));
            appendDefinition(identifiers, strings.overviewGeneration, overview.publishedGenerationId == null ? strings.notAvailable : overview.publishedGenerationId);
            appendDefinition(identifiers, strings.overviewAnalysis, overview.latestAnalysis ? overview.latestAnalysis.id : strings.notAvailable);
            if (overview.lastScan) {
                appendDefinition(identifiers, overview.lastScan.changed ? strings.lastScanChanged : strings.lastScanUnchanged, '#' + overview.lastScan.generationId + ' / #' + overview.lastScan.analysisBatchId);
                var changeReasons = overview.lastScan.changeReasons || [];
                if (changeReasons.length) appendDefinition(identifiers, strings.overviewScanChanges, changeReasons.map(function (reason) { return strings.staleReasonLabels[reason] || reason; }).join(' · '), 'wide');
            }
            renderDatabase(overview.databaseHealth || {}, overview.phaseTimings || []);
            followLatestAnalysis(overview.latestAnalysis || null);
            setViewState('#FontOverviewState', 'ready', '');
            query('#ExportAnalysisButton').disabled = !overview.latestAnalysis;
            return overview;
        }).catch(function (error) {
            if (loadId !== fontManagementState.overviewLoadId || isAbortError(error)) return;
            setViewState('#FontOverviewState', 'error', formatText(strings.errorState, errorMessage(error)));
        });
    }

    // Reads the overview again after work that can publish an analysis or change what its report offers, and the report
    // with it while that is what is shown.
    function reloadAfterAnalysis() {
        return loadFontOverview().then(function () {
            if (fontManagementState.activeView === 'analysis') return loadFontAnalysis();
        });
    }

    // The overview never replaces a batch the administrator picked, nor the batch of the report being shown: that one
    // changes only together with its rows, in loadFontAnalysis.
    function followLatestAnalysis(latest) {
        fontManagementState.latestAnalysisId = latest ? latest.id : null;
        if (fontManagementState.activeView === 'analysis') return;
        if (fontManagementState.analysisBatchPicked && (!latest || latest.id !== fontManagementState.analysisBatchId)) return;
        setAnalysisBatch(latest);
    }

    // The only place the selected analysis batch changes: file selections, the report page and its rows belong to one batch.
    function setAnalysisBatch(batch) {
        var batchId = batch ? batch.id : null;
        if (batchId !== fontManagementState.analysisBatchId) {
            fontManagementState.selectedFileIds.clear();
            fontManagementState.reportPage = 1;
            clearElement(query('#analysis-report-rows'));
        }

        fontManagementState.analysisBatchId = batchId;
        fontManagementState.analysisBatch = batch;
    }

    function analysisValidityText(batch) {
        var strings = currentStrings();
        return [batch.isCurrent === true ? strings.analysisCurrent : strings.analysisStale, analysisValidityReasons(batch)].filter(Boolean).join(' · ');
    }

    // Why the analysis is stale, if it is, and the inventory generation it describes.
    function analysisValidityReasons(batch) {
        var strings = currentStrings();
        var parts = (batch.staleReasons || []).map(function (reason) { return strings.staleReasonLabels[reason] || reason; });
        if (batch.generationId != null) parts.push(strings.overviewGeneration + ' #' + batch.generationId);
        return parts.join(' · ');
    }

    function appendMetricGroup(parent, className) {
        var group = appendElement(parent, 'dl', className);
        return group;
    }

    function populateAnalysisBatches(page) {
        var select = query('#AnalysisBatchSelect');
        clearElement(select);
        (page.items || []).forEach(function (batch) {
            var option = appendElement(select, 'option');
            option.value = String(batch.id);
            option.textContent = '#' + batch.id + ' · ' + localizedEnumName(batch.status, ['Running', 'Complete', 'Stale', 'Failed'], currentStrings().analysisStatuses) + ' · ' + analysisValidityText(batch) + ' · ' + formatDate(batch.completedUtc || batch.startedUtc);
            option.dataset.batch = JSON.stringify(batch);
        });
        if (page.items && page.items.length) {
            var picked = fontManagementState.analysisBatchPicked;
            var wantedId = picked || fontManagementState.latestAnalysisId === null ? fontManagementState.analysisBatchId : fontManagementState.latestAnalysisId;
            var wanted = page.items.find(function (batch) { return batch.id === wantedId; });
            var selected = wanted || page.items[0];
            fontManagementState.analysisBatchPicked = picked && !!wanted;
            select.value = String(selected.id);
            setAnalysisBatch(selected);
        }
    }

    function loadFontAnalysis() {
        var strings = currentStrings();
        var loadId = ++fontManagementState.analysisLoadId;
        setViewState('#FontReportState', 'loading', strings.loadingState);
        return getFontJson('analysis-batches', { page: 1, pageSize: fontPageSize() }).then(function (page) {
            if (loadId !== fontManagementState.analysisLoadId) return;
            populateAnalysisBatches(page);
            return loadAnalysisReports();
        }).catch(function (error) {
            if (loadId !== fontManagementState.analysisLoadId || isAbortError(error)) return;
            setViewState('#FontReportState', 'error', formatText(strings.errorState, errorMessage(error)));
        });
    }

    function updateReportSelection() {
        var selected = fontManagementState.selectedFileIds;
        var current = !!fontManagementState.analysisBatch && fontManagementState.analysisBatch.isCurrent === true;
        setElementText('#ReportSelectionStatus', formatText(currentStrings().selectedFilesStatus, selected.size));
        query('#QuarantineSelectedButton').disabled = !selected.size || !current || fontManagementState.quarantineInFlight;
        query('#ClearReportSelectionButton').disabled = !selected.size;
        query('#QuarantineAllVerifiedButton').disabled = !current || fontManagementState.quarantineInFlight;
        queryAll('[data-report-file-id]').forEach(function (checkbox) {
            checkbox.checked = selected.has(Number(checkbox.getAttribute('data-report-file-id')));
        });
        queryAll('[data-report-plan-files]').forEach(function (button) {
            var fileIds = JSON.parse(button.getAttribute('data-report-plan-files'));
            var allSelected = fileIds.every(function (id) { return selected.has(id); });
            button.textContent = allSelected ? currentStrings().deselectPlan : currentStrings().selectPlan;
            button.setAttribute('aria-pressed', String(allSelected));
        });
        var pageFileIds = reportPageFileIds();
        var selectPage = query('#ReportSelectPageButton');
        selectPage.disabled = !pageFileIds.length;
        setElementText(selectPage, pageFileIds.length && pageFileIds.every(function (id) { return selected.has(id); })
            ? currentStrings().deselectPage : currentStrings().selectPage);
    }

    // The quarantine candidates shown on the current report page, including those inside folded file lists.
    function reportPageFileIds() {
        return Array.from(queryAll('[data-report-file-id]')).map(function (checkbox) {
            return Number(checkbox.getAttribute('data-report-file-id'));
        });
    }

    // Selects every listed file, or clears them when all are selected already.
    function toggleReportFiles(fileIds) {
        var selected = fontManagementState.selectedFileIds;
        var all = fileIds.every(function (id) { return selected.has(id); });
        fileIds.forEach(function (id) {
            if (all) selected.delete(id);
            else selected.add(id);
        });
        updateReportSelection();
    }

    function renderReplacementReport(item) {
        var strings = currentStrings();
        var plan = item.replacement;
        var files = plan.files || [];
        var retained = files.filter(function (file) { return decisionName(file.decision) !== 'QuarantineCandidate'; });
        var candidates = files.filter(function (file) { return decisionName(file.decision) === 'QuarantineCandidate'; });
        var card = document.createElement('article');
        card.className = 'fontReportCard fontReportCard--replacement';
        var header = appendElement(card, 'div', 'fontCardHeader');
        appendElement(header, 'h3', 'fontCardTitle', strings.replacementTitle);
        appendBadge(header, formatText(strings.groupReclaimable, formatBytes(plan.reclaimableBytes)), false);
        appendElement(header, 'span', 'fontCardMeta', strings.batchColumn + ' #' + item.analysisBatchId);
        appendElement(card, 'p', 'fontReplacementSummary', formatText(strings.replacementSummary, retained.length, candidates.length));
        var kinds = appendElement(card, 'div', 'fontReplacementKinds');
        (plan.relationshipKinds || []).forEach(function (kind) { appendBadge(kinds, relationshipName(kind), false); });
        var columns = appendElement(card, 'div', 'fontReplacementGrid');
        function appendFiles(items, headingText, candidate) {
            var section = appendElement(columns, 'section', 'fontReplacementColumn');
            appendElement(section, 'h4', '', headingText);
            var list = appendElement(section, 'div', 'fontReplacementFiles');
            function appendFile(parent, file) {
                var entry = appendElement(parent, 'div', 'fontReplacementFile');
                if (candidate) {
                    var selection = appendElement(entry, 'label', 'fontFileSelection');
                    var checkbox = appendElement(selection, 'input');
                    checkbox.type = 'checkbox';
                    checkbox.checked = fontManagementState.selectedFileIds.has(file.fileId);
                    checkbox.setAttribute('data-report-file-id', String(file.fileId));
                    var filename = (file.path || '').split(/[\\/]/).pop();
                    checkbox.setAttribute('aria-label', strings.selectColumn + ' ' + filename);
                    checkbox.addEventListener('change', function () {
                        if (checkbox.checked) fontManagementState.selectedFileIds.add(file.fileId);
                        else fontManagementState.selectedFileIds.delete(file.fileId);
                        updateReportSelection();
                    });
                    appendElement(selection, 'span', '', strings.selectColumn + ' · ' + formatText(strings.groupFaceCount, file.faceCount));
                } else {
                    appendBadge(entry, formatText(strings.groupFaceCount, file.faceCount), false);
                }
                appendPath(entry, '', file.path);
                (file.reasons || []).forEach(function (reason) {
                    appendElement(entry, 'p', 'fontGroupFileMeta', localizeRetentionReason(reason));
                });
            }
            items.slice(0, 3).forEach(function (file) { appendFile(list, file); });
            if (items.length > 3) {
                var more = appendDisclosure(list, formatText(strings.moreFiles, items.length - 3), 'fontDisclosure');
                items.slice(3).forEach(function (file) { appendFile(more, file); });
            }
        }
        appendFiles(retained, strings.retainedFilesTitle, false);
        appendFiles(candidates, strings.candidateFilesTitle, true);
        var actions = appendElement(card, 'div', 'fontActionBar');
        var selectPlan = appendElement(actions, 'button');
        selectPlan.type = 'button';
        selectPlan.setAttribute('is', 'emby-button');
        selectPlan.className = 'raised emby-button';
        var candidateIds = candidates.map(function (file) { return file.fileId; });
        selectPlan.setAttribute('data-report-plan-files', JSON.stringify(candidateIds));
        var allSelected = candidateIds.every(function (id) { return fontManagementState.selectedFileIds.has(id); });
        selectPlan.textContent = allSelected ? strings.deselectPlan : strings.selectPlan;
        selectPlan.setAttribute('aria-pressed', String(allSelected));
        selectPlan.addEventListener('click', function () {
            toggleReportFiles(candidateIds);
        });
        var details = appendDisclosure(card, strings.replacementEvidence, 'fontDisclosure');
        var target = appendElement(details, 'div', 'fontDetailContent');
        details.addEventListener('toggle', function () {
            if (!details.open || details.dataset.loaded || details.dataset.loading) return;
            details.dataset.loading = 'true';
            loadGroupDetail(item.analysisBatchId, plan.groupId, target).then(function (loaded) {
                if (loaded) details.dataset.loaded = 'true';
                delete details.dataset.loading;
            });
        });
        return card;
    }

    function renderAnalysisReports(page) {
        var strings = currentStrings();
        var list = query('#analysis-report-rows');
        clearElement(list);
        (page.items || []).forEach(function (item) {
            if (item.replacement) {
                list.appendChild(renderReplacementReport(item));
                return;
            }
            var card = document.createElement('article');
            card.className = 'fontReportCard';
            var header = appendElement(card, 'div', 'fontCardHeader');
            appendElement(header, 'h3', 'fontCardTitle', item.isUnclassifiable ? (item.relationId == null ? strings.unclassifiableFileState : strings.unclassifiablePairState) : relationshipName(item.relationshipKind));
            appendBadge(header, actionName(item.action), item.action === 3 || item.action === 'Conflict' || item.action === 'conflict');
            appendElement(header, 'span', 'fontCardMeta', strings.batchColumn + ' #' + item.analysisBatchId);

            var paths = appendElement(card, 'div', 'fontPathGrid');
            var pairPaths = item.pairEvidence && item.pairEvidence.leftFace && item.pairEvidence.rightFace
                ? [item.pairEvidence.leftFace.path, item.pairEvidence.rightFace.path]
                : item.paths || [];
            pairPaths.forEach(function (path, index) {
                appendPath(paths, formatText(strings.reportPath, index + 1), path);
            });
            renderPairSummary(card, item);
            if (item.isUnclassifiable && !item.pairEvidence) {
                var fileDiagnostic = appendElement(card, 'div', 'fontDetailGrid fontPairSummary');
                appendDetail(fileDiagnostic, strings.diagnosticLabel, formatDiagnostic(item.diagnostic || strings.missingDiagnosticHint));
                appendElement(card, 'p', 'fontPairGuidance', labelled(strings.handlingAdvice, strings.unclassifiableFileGuidance));
            }

            var details = appendDisclosure(card, strings.showEvidence, 'fontDisclosure');
            onFirstOpen(details, function () { renderReportEvidence(details, item); });
            list.appendChild(card);
        });
        updateReportSelection();
        fontManagementState.reportTotal = Number(page.totalCount || 0);
        renderPager(fontPagers.report, page.page);
        setViewState('#FontReportState', fontManagementState.reportTotal ? 'ready' : 'empty', fontManagementState.reportTotal ? '' : strings.emptyState);
    }

    function renderReportEvidence(details, item) {
        var strings = currentStrings();
        var content = appendElement(details, 'div', 'fontDetailContent');
        if ((item.directories || []).length || (item.technologies || []).length) {
            var metadata = appendElement(content, 'div', 'fontDetailGrid');
            if ((item.directories || []).length) appendDetail(metadata, strings.directoryFilter, item.directories.join(' · '));
            if ((item.technologies || []).length) appendDetail(metadata, strings.technologyFilter, item.technologies.join(', '));
        }

        if (item.diagnostic) {
            appendElement(content, 'p', 'fontDiagnostic', labelled(strings.diagnosticLabel, formatDiagnostic(item.diagnostic)));
        }

        var pair = item.pairEvidence;
        if (pair) {
            appendElement(content, 'h4', '', strings.comparisonEvidence);
            var comparison = appendElement(content, 'div', 'fontDetailGrid');
            var contentAreas = (pair.differenceTypes || []).filter(function (value) { return !!strings.semanticDifferenceLabels[reportKindKey(value)]; });
            if (contentAreas.length) appendDetail(comparison, strings.differenceTypes, contentAreas.map(semanticDifferenceName).join(', '));
            if (pair.sharedNames && pair.sharedNames.length) appendDetail(comparison, strings.sharedNamesLabel, pair.sharedNames.join(' · '));
            faceFieldDifferences(pair.leftFace, pair.rightFace).forEach(function (field) { appendDetail(comparison, field[0], field[1]); });
            appendDetail(comparison, strings.differingCodePoints, (pair.differingCodePoints || []).map(function (point) {
                return String(point) + ' (U+' + Number(point).toString(16).toUpperCase().padStart(4, '0') + ')';
            }).join(', '));
            appendDetail(comparison, formatText(strings.fileCanReplace, 1, 2), pair.leftCanReplaceRight ? strings.yesValue : strings.noValue);
            appendDetail(comparison, formatText(strings.fileCanReplace, 2, 1), pair.rightCanReplaceLeft ? strings.yesValue : strings.noValue);
            if (pair.collectionFaceImpact && pair.collectionFaceImpact.length) appendDetail(comparison, strings.collectionFaceImpact, localizeCollectionImpact(pair.collectionFaceImpact));
            var faceGrid = appendElement(content, 'div', 'fontScoreGrid');
            [pair.leftFace, pair.rightFace].forEach(function (face, index) {
                if (!face) return;
                var faceCard = appendElement(faceGrid, 'div', 'fontScoreCard');
                appendElement(faceCard, 'h5', '', formatText(strings.pairFace, index + 1, face.faceId));
                var values = appendElement(faceCard, 'div', 'fontDetailGrid');
                appendDetail(values, strings.familyLabel, face.family);
                appendDetail(values, strings.styleLabel, face.style);
                appendDetail(values, strings.weightLabel, face.weight);
                appendDetail(values, strings.widthLabel, face.width);
                appendDetail(values, strings.italicLabel, face.italic ? strings.yesValue : strings.noValue);
                appendDetail(values, strings.postScriptLabel, face.postScriptName);
                appendDetail(values, strings.versionLabel, face.version);
                appendDetail(values, strings.digestLabel, face.strictFingerprint);
                var reason = index === 0 ? pair.leftDiagnostic : pair.rightDiagnostic;
                if (reason) appendDetail(values, strings.diagnosticLabel, formatDiagnostic(reason));
            });
        }

        if (item.scores && item.scores.length) {
            appendElement(content, 'h4', '', strings.scoreBreakdown);
            var scoreHints = appendElement(content, 'div', 'fontEvidenceNotes');
            [strings.verificationHint, strings.embeddingHint, strings.modifiedScoreHint].forEach(function (hint) {
                appendElement(scoreHints, 'p', '', hint);
            });
            var scoreGrid = appendElement(content, 'div', 'fontScoreGrid');
            item.scores.forEach(function (score) {
                var scoreCard = appendElement(scoreGrid, 'div', 'fontScoreCard');
                appendElement(scoreCard, 'h5', '', 'Face #' + score.faceId + ' · ' + formatNumber(score.retentionScore));
                var components = appendElement(scoreCard, 'div', 'fontDetailGrid');
                Object.keys(strings.scoreComponents).forEach(function (key) {
                    appendDetail(components, strings.scoreComponents[key], (score.components || {})[key]);
                });
                appendElement(scoreCard, 'h5', '', strings.verificationDetails);
                var verificationList = appendElement(scoreCard, 'ul');
                var deferred = [];
                var notApplicable = [];
                Object.entries(score.verification || {}).forEach(function (entry) {
                    if (!Object.prototype.hasOwnProperty.call(strings.verificationLabels, entry[0])) {
                        return;
                    }
                    var state = enumName(entry[1], verificationStatusNames);
                    if (state === 'Unknown' && entry[0] !== 'embeddingRights') {
                        deferred.push(strings.verificationLabels[entry[0]] || entry[0]);
                        return;
                    }
                    if (state === 'NotApplicable') {
                        notApplicable.push(strings.verificationLabels[entry[0]] || entry[0]);
                        return;
                    }
                    appendElement(verificationList, 'li', '', labelled(strings.verificationLabels[entry[0]] || entry[0], verificationStatusText(entry[0], entry[1])))
                        .dataset.state = state.toLowerCase();
                });
                if (deferred.length) {
                    appendElement(scoreCard, 'p', 'fontDeferredChecks', labelled(strings.deferredVerification, deferred.join(strings.listSeparator)));
                }
                if (notApplicable.length) {
                    appendElement(scoreCard, 'p', 'fontDeferredChecks', labelled(strings.notApplicableVerification, notApplicable.join(strings.listSeparator)));
                }
            });
        }

        if (item.retainedRationale && item.retainedRationale.length) {
            appendElement(content, 'h4', '', strings.retainedRationale);
            var rationaleList = appendElement(content, 'ul');
            item.retainedRationale.forEach(function (reason) {
                appendElement(rationaleList, 'li', '', localizeRetentionReason(reason));
            });
        }
    }

    function loadAnalysisReports() {
        var loadId = ++fontManagementState.reportLoadId;
        if (!fontManagementState.analysisBatchId) {
            renderAnalysisReports({ items: [], page: 1, totalCount: 0 });
            return Promise.resolve();
        }
        setViewState('#FontReportState', 'loading', currentStrings().loadingState);
        var filters = fontManagementState.reportFilters;
        return getFontJson('reports', {
            page: fontManagementState.reportPage,
            pageSize: fontPageSize(),
            analysisBatchId: fontManagementState.analysisBatchId,
            relationship: filters.relationship,
            unclassifiable: filters.unclassifiable,
            directory: filters.directory,
            technology: filters.technology,
            action: filters.action
        }).then(function (page) {
            if (loadId !== fontManagementState.reportLoadId) return;
            renderAnalysisReports(page);
        }).catch(function (error) {
            if (loadId !== fontManagementState.reportLoadId || isAbortError(error)) return;
            setViewState('#FontReportState', 'error', formatText(currentStrings().errorState, errorMessage(error)));
        });
    }

    function readReportFilters() {
        return {
            relationship: query('#ReportRelationshipFilter').value,
            unclassifiable: query('#ReportUnclassifiableFilter').value,
            directory: query('#ReportDirectoryFilter').value,
            technology: query('#ReportTechnologyFilter').value,
            action: query('#ReportActionFilter').value
        };
    }

    function renderGroupDetail(detail, target) {
        var strings = currentStrings();
        clearElement(target);
        var group = detail.group || {};
        var members = group.members || [];
        var pairs = detail.pairs || [];
        var faces = new Map();
        pairs.forEach(function (pair) {
            if (pair.leftFace) faces.set(pair.leftFaceId, pair.leftFace);
            if (pair.rightFace) faces.set(pair.rightFaceId, pair.rightFace);
        });
        var files = new Map();
        members.forEach(function (member) {
            if (member.face) faces.set(member.faceId, member.face);
            if (!files.has(member.fileId)) files.set(member.fileId, []);
            files.get(member.fileId).push(member);
        });

        var header = appendElement(target, 'div', 'fontCardHeader');
        appendElement(header, 'h3', 'fontCardTitle', formatText(strings.groupHeading, group.id, files.size, members.length));
        if (group.reclaimableBytes) appendBadge(header, formatText(strings.groupReclaimable, formatBytes(group.reclaimableBytes)), false);

        appendElement(target, 'h4', 'fontGroupSectionTitle', strings.groupFilesTitle);
        var fileGrid = appendElement(target, 'div', 'fontGroupFileGrid');
        files.forEach(function (fileMembers, fileId) {
            var card = appendElement(fileGrid, 'div', 'fontGroupFileCard');
            var candidate = fileMembers.every(function (member) {
                return decisionName(member.decision) === 'QuarantineCandidate';
            });
            var decision = localizedEnumName(candidate ? 'QuarantineCandidate' : 'Retained', ['Retained', 'QuarantineCandidate'], strings.decisionLabels);
            appendBadge(card, decision, candidate);
            var knownFace = fileMembers.map(function (member) { return faces.get(member.faceId); }).find(Boolean);
            appendPath(card, formatText(strings.fileNumber, fileId), knownFace && knownFace.path);
            appendElement(card, 'span', 'fontDetailLabel', strings.groupFacesLabel);
            var faceList = appendElement(card, 'ul');
            fileMembers.forEach(function (member) {
                var face = faces.get(member.faceId);
                appendElement(faceList, 'li', '', (face ? [face.family, face.style].filter(Boolean).join(' · ') + ' · ' : '') + 'Face #' + member.faceId);
            });
            var reasons = Array.from(new Set(fileMembers.map(function (member) { return localizeRetentionReason(member.reason); })));
            reasons.forEach(function (reason) {
                appendElement(card, 'p', 'fontGroupFileMeta', labelled(strings.reasonColumn, reason));
            });
            var retentionScores = Array.from(new Set(fileMembers.map(function (member) { return member.retentionScore; })));
            var scoreDetails = appendDisclosure(card, strings.scoreBreakdown + ' · ' + retentionScores.join(' / '), 'fontDisclosure');
            fileMembers.forEach(function (member) {
                appendElement(scoreDetails, 'h5', '', 'Face #' + member.faceId + ' · ' + member.retentionScore);
                var scoreGrid = appendElement(scoreDetails, 'div', 'fontDetailGrid');
                Object.keys(strings.scoreComponents).forEach(function (key) {
                    appendDetail(scoreGrid, strings.scoreComponents[key], (member.score || {})[key]);
                });
            });
        });

        appendElement(target, 'h4', 'fontGroupSectionTitle', formatText(strings.groupPairsTitle, pairs.length));
        if (!pairs.length) {
            appendElement(target, 'p', '', strings.groupNoPairs);
        }
        function appendPair(parent, pair) {
            var leftName = pair.leftFace && pair.leftFace.path ? pair.leftFace.path.split(/[\\/]/).pop() : 'Face #' + pair.leftFaceId;
            var rightName = pair.rightFace && pair.rightFace.path ? pair.rightFace.path.split(/[\\/]/).pop() : 'Face #' + pair.rightFaceId;
            var item = appendDisclosure(parent, leftName + ' ↔ ' + rightName + ' · ' + relationshipName(pair.relationshipKind), 'fontDisclosure fontGroupPair');
            onFirstOpen(item, function () { renderReportEvidence(item, { pairEvidence: pair }); });
        }
        var replacementPairs = pairs.filter(function (pair) { return pair.leftCanReplaceRight || pair.rightCanReplaceLeft; });
        if (replacementPairs.length) {
            var pairList = appendElement(target, 'div', 'fontGroupPairList');
            replacementPairs.forEach(function (pair) { appendPair(pairList, pair); });
        }
        var otherPairs = pairs.filter(function (pair) { return !pair.leftCanReplaceRight && !pair.rightCanReplaceLeft; });
        if (otherPairs.length) {
            var other = appendDisclosure(target, formatText(strings.groupOtherPairs, otherPairs.length), 'fontDisclosure');
            var otherList = appendElement(other, 'div', 'fontGroupPairList');
            otherPairs.forEach(function (pair) { appendPair(otherList, pair); });
        }

        var constraints = detail.hardConstraints || [];
        var reasons = detail.skipReasons || [];
        if (constraints.length || reasons.length) {
            var technical = appendDisclosure(target, strings.groupTechnicalTitle, 'fontDisclosure fontGroupTechnical');
            if (constraints.length) {
                appendElement(technical, 'h4', '', strings.groupConstraintsTitle);
                var constraintList = appendElement(technical, 'ul');
                constraints.forEach(function (constraint) {
                    appendElement(constraintList, 'li', '', strings.constraintLabels[constraint] || constraint);
                });
            }
            if (reasons.length) {
                appendElement(technical, 'h4', '', strings.groupReasonsTitle);
                var reasonList = appendElement(technical, 'ul');
                reasons.forEach(function (reason) {
                    appendElement(reasonList, 'li', '', localizeRetentionReason(reason));
                });
            }
        }
    }

    function loadGroupDetail(batchId, groupId, target) {
        clearElement(target);
        target.textContent = currentStrings().loadingState;
        return getFontJson('analysis-batches/' + batchId + '/groups/' + groupId).then(function (detail) {
            target.textContent = '';
            renderGroupDetail(detail, target);
            return true;
        }).catch(function (error) {
            target.textContent = isAbortError(error) ? '' : formatText(currentStrings().errorState, errorMessage(error));
            return false;
        });
    }

    function confirmAllVerified() {
        var strings = currentStrings();
        var selectedBatch = fontManagementState.analysisBatch;
        if (!selectedBatch || selectedBatch.isCurrent !== true) {
            setOperationNotice(strings.serverErrors['analysis-stale']);
            return Promise.resolve();
        }
        var batchId = fontManagementState.analysisBatchId;
        if (!batchId || fontManagementState.quarantineInFlight || !window.confirm(strings.confirmAllVerifiedFirst)) return Promise.resolve();
        setViewState('#FontReportState', 'loading', strings.loadingState);

        function selectionIsUnchanged() {
            return fontManagementState.analysisBatchId === batchId && fontManagementState.analysisBatch === selectedBatch;
        }

        return getFontJson('overview').then(function (overview) {
            if (!selectionIsUnchanged()) return;
            var latest = overview.latestAnalysis;
            if (!latest || latest.id !== batchId || latest.isCurrent !== true) {
                setViewState('#FontReportState', 'error', strings.serverErrors['analysis-stale']);
                return;
            }

            var itemCount = Number(overview.eligibleQuarantineCount || 0);
            var bytes = Number(overview.reclaimableBytes || 0);
            setViewState('#FontReportState', itemCount ? 'ready' : 'empty', itemCount ? '' : strings.emptyState);
            if (!itemCount) return;
            var confirmation = formatNamedText(strings.confirmAllVerified, {
                batchId: batchId,
                itemCount: itemCount,
                bytes: bytes
            });
            if (!window.confirm(confirmation) || !selectionIsUnchanged()) return;
            return queueQuarantine('operations/quarantine/all-verified', {
                batchId: batchId,
                confirmAllVerified: true
            }, null);
        }).catch(function (error) {
            if (!selectionIsUnchanged() || isAbortError(error)) return;
            setViewState('#FontReportState', 'error', formatText(strings.errorState, errorMessage(error)));
        });
    }

    // Both quarantine buttons stay disabled until the server answers. Once it accepts, the queued files leave the
    // selection (null means every candidate was queued), and when the work ends the overview counts and the report
    // are read again because quarantined files no longer count as eligible.
    function queueQuarantine(path, body, queuedFileIds) {
        var batchId = fontManagementState.analysisBatchId;
        function settle() {
            fontManagementState.quarantineInFlight = false;
            updateReportSelection();
        }

        fontManagementState.quarantineInFlight = true;
        updateReportSelection();
        return queueOperation(path, body, function () {
            if (fontManagementState.analysisBatchId === batchId) {
                if (queuedFileIds) queuedFileIds.forEach(function (id) { fontManagementState.selectedFileIds.delete(id); });
                else fontManagementState.selectedFileIds.clear();
            }
            settle();
        }, function (error) {
            // The server names the selected files another quarantine already holds or has queued. They leave the
            // selection, so the next try sends only the rest instead of being refused again.
            if (!queuedFileIds || error.code !== 'quarantine-already-active' || !error.fileIds || !error.fileIds.length) return null;
            if (fontManagementState.analysisBatchId === batchId) {
                error.fileIds.forEach(function (id) { fontManagementState.selectedFileIds.delete(Number(id)); });
            }
            return formatText(currentStrings().quarantineAlreadyActiveFiles, error.fileIds.length);
        }).then(function (operation) {
            if (fontManagementState.quarantineInFlight) settle();
            return reloadAfterAnalysis().then(function () { return operation; });
        });
    }

    var quarantineStatusNames = ['Pending', 'Staged', 'Quarantined', 'Restored', 'Purged', 'EvidenceDrift', 'ReplacementMissing', 'DestinationOccupied', 'FailedVerification', 'FailedIo', 'Cancelled', 'Restoring', 'Promoted'];

    // The restore checkboxes on the current quarantine page, each with the item it selects.
    var quarantineCheckboxes = [];

    function selectQuarantineItem(entry, selected) {
        entry.checkbox.checked = selected;
        if (selected) fontManagementState.quarantineSelections.set(entry.item.id, { batchId: entry.item.maintenanceBatchId, fileId: entry.item.fileId });
        else fontManagementState.quarantineSelections.delete(entry.item.id);
    }

    function updateQuarantineSelection() {
        var strings = currentStrings();
        var count = fontManagementState.quarantineSelections.size;
        var selectPage = query('#QuarantineSelectPageButton');
        selectPage.hidden = !quarantineCheckboxes.length;
        setElementText(selectPage, quarantineCheckboxes.length && count === quarantineCheckboxes.length ? strings.deselectPage : strings.selectPage);
        setElementText('#QuarantineSelectionStatus', quarantineCheckboxes.length ? formatText(strings.selectedItemsStatus, count) : '');
    }

    function renderQuarantineItems(items) {
        var strings = currentStrings();
        var list = query('#FontQuarantineRows');
        var entries = items || [];
        var now = Date.now();
        clearElement(list);
        fontManagementState.quarantineSelections.clear();
        quarantineCheckboxes = [];
        entries.forEach(function (item) {
            var status = enumName(item.status, quarantineStatusNames);
            // The server decides which items can be restored; the page only offers what it allows.
            var canRestore = item.canRestore === true;
            var card = document.createElement('article');
            card.className = 'fontQuarantineCard' + (item.error ? ' fontQuarantineCard--attention' : '');
            var header = appendElement(card, 'div', 'fontCardHeader');
            if (canRestore) {
                var checkbox = appendElement(header, 'input');
                checkbox.type = 'checkbox';
                checkbox.setAttribute('aria-label', strings.selectColumn + ' ' + formatText(strings.fileNumber, item.fileId));
                var entry = { checkbox: checkbox, item: item };
                checkbox.addEventListener('change', function () {
                    selectQuarantineItem(entry, checkbox.checked);
                    updateQuarantineSelection();
                });
                quarantineCheckboxes.push(entry);
            }
            appendElement(header, 'h3', 'fontCardTitle', (item.sourcePath || '').split(/[\\/]/).pop() || formatText(strings.fileNumber, item.fileId));
            // A stopped item kept the state its request left it in, but nothing will carry it further.
            appendBadge(header, item.stopped ? strings.quarantineStopped : localizedEnumName(item.status, quarantineStatusNames, strings.quarantineStatuses), !!item.error || item.stopped === true);
            // Purging removes only quarantined copies past their expiry, so those are the ones it marks.
            var expires = item.expiresUtc ? new Date(item.expiresUtc).getTime() : NaN;
            if (status === 'Quarantined' && expires <= now) appendBadge(header, strings.quarantineExpired, true);
            var paths = appendElement(card, 'div', 'fontPathGrid');
            appendPath(paths, strings.oldPathColumn, item.sourcePath);
            if (item.quarantinePath && status !== 'Pending' && status !== 'Cancelled') {
                appendPath(paths, status === 'Quarantined' || status === 'Restoring' ? strings.quarantinePath : strings.quarantineTargetPath, item.quarantinePath);
            }
            var meta = appendElement(card, 'div', 'fontQuarantineMeta');
            var metaValues = [formatText(strings.fileNumber, item.fileId)];
            if (item.expiresUtc) metaValues.push(labelled(strings.expiryColumn, formatDate(item.expiresUtc)));
            metaValues.forEach(function (value) {
                appendElement(meta, 'span', '', value);
            });
            if (item.error) {
                appendElement(card, 'p', 'fontDiagnostic', labelled(strings.errorColumn, failureText(item.error)));
            }
            if (item.stopped) {
                appendElement(card, 'p', 'fontDiagnostic', strings.quarantineStoppedNote);
            }
            list.appendChild(card);
        });
        // Restore is offered wherever the server allows it, which includes failed restores that can be tried again.
        query('#RestoreSelectedButton').hidden = !entries.some(function (item) { return item.canRestore === true; });
        updateQuarantineSelection();
        setViewState('#FontQuarantineState', entries.length ? 'ready' : 'empty', entries.length ? '' : strings.emptyState);
    }

    function loadFontQuarantine() {
        var strings = currentStrings();
        var loadId = ++fontManagementState.quarantineLoadId;
        ['quarantined', 'pending', 'failed'].forEach(function (status) {
            var id = '#Quarantine' + status.charAt(0).toUpperCase() + status.slice(1) + 'Tab';
            query(id).setAttribute('aria-pressed', status === fontManagementState.quarantineStatus ? 'true' : 'false');
        });
        query('.fontQuarantineTabs').setAttribute('aria-label', strings.quarantineStatusFilter);
        query('#RestoreSelectedButton').hidden = true;
        query('#QuarantineSelectPageButton').hidden = true;
        setElementText('#QuarantineSelectionStatus', '');
        setViewState('#FontQuarantineState', 'loading', strings.loadingState);
        return getFontJson('quarantine/items', {
            page: fontManagementState.quarantinePage,
            pageSize: fontPageSize(),
            status: fontManagementState.quarantineStatus
        }).then(function (page) {
            if (loadId !== fontManagementState.quarantineLoadId) return;
            fontManagementState.quarantineTotal = Number(page.totalCount || 0);
            // Restoring or purging can shrink the list below the page being shown; show its new last page instead.
            var lastPage = pageCount(fontManagementState.quarantineTotal);
            if (!(page.items || []).length && fontManagementState.quarantineTotal && fontManagementState.quarantinePage > lastPage) {
                fontManagementState.quarantinePage = lastPage;
                return loadFontQuarantine();
            }
            renderPager(fontPagers.quarantine, page.page);
            renderQuarantineItems(page.items || []);
        }).catch(function (error) {
            if (loadId !== fontManagementState.quarantineLoadId || isAbortError(error)) return;
            setViewState('#FontQuarantineState', 'error', formatText(strings.errorState, errorMessage(error)));
        });
    }

    function namingErrorText(error) {
        var strings = currentStrings();
        var text = String(error || '');
        if (strings.namingErrors[text]) return strings.namingErrors[text];
        if (strings.renameErrors[text]) return strings.renameErrors[text];
        if (failureText(text) !== text) return failureText(text);
        Object.keys(strings.namingErrors).forEach(function (code) {
            text = text.split(code).join(strings.namingErrors[code]);
        });
        return text;
    }

    function readNamingRules() {
        return {
            fileNameTemplate: query('#txtFontFileNameTemplate').value,
            folderTemplate: query('#txtFontFolderTemplate').value,
            removeEmptyDirectories: !!query('#chkRemoveEmptyFontDirectories').checked,
            formatVersion: 2
        };
    }

    function validateNamingRules() {
        return postFontJson('rename/templates/validate', readNamingRules()).then(function (result) {
            fontManagementState.namingDefault = result.defaultFileNameTemplate;
            fontManagementState.namingFields = result.fields || [];
            renderNamingHelp();
            var errors = result.errors || [];
            setElementText('#FontNamingValidation', errors.map(function (error) {
                return formatText(currentStrings().ruleErrorPosition, Number(error.offset) + 1, namingErrorText(error.code));
            }).join('\n'));
            if (errors.length) {
                var first = errors[0];
                var input = query(first.field === 'FontFolderTemplate' ? '#txtFontFolderTemplate' : '#txtFontFileNameTemplate');
                if (input.focus) input.focus();
                if (input.setSelectionRange) input.setSelectionRange(first.offset, first.offset + 1);
            }
            return errors.length === 0;
        });
    }

    function renderNamingHelp() {
        var strings = currentStrings();
        var content = query('#FontNamingHelpContent');
        clearElement(content);
        fontManagementState.namingFields.forEach(function (field) {
            var description = strings.fieldDescriptions[field.name] || field.name;
            var policy = strings.missingPolicies[field.missingBehavior] || field.missingBehavior;
            appendDetail(content, '{' + field.name + '}', description + '\n' + policy);
        });
        appendDetail(content, strings.namingDefaultLabel, fontManagementState.namingDefault);
        appendDetail(content, strings.namingHelp, strings.namingExamples);
        appendDetail(content, strings.namingFieldUsage, strings.namingFieldUsageHelp);
        appendDetail(content, strings.namingFormatting, strings.namingSyntax);
        appendDetail(content, strings.namingCollisionRule, strings.namingCollisionHelp);
    }

    function renderRenameRules() {
        var strings = currentStrings();
        var context = fontManagementState.renameContext;
        var rules = context && context.rules;
        var box = query('#RenameRulesValues');
        clearElement(box);
        if (rules) {
            appendDetail(box, strings.fileNameRule, rules.fileNameTemplate);
            appendDetail(box, strings.folderRule, rules.folderTemplate || strings.originalDirectory);
            appendDetail(box, strings.removeEmptyDirs, rules.removeEmptyDirectories ? strings.yesValue : strings.noValue);
            appendDetail(box, strings.namingCollisionRule, strings.namingCollisionHelp);
            appendDetail(box, strings.overviewGeneration, context.generationId);
            appendDetail(box, strings.batchColumn, context.analysisBatchId);
        }
        query('#NormalizeSelectedButton').disabled = !context || !fontManagementState.renameCurrent || fontManagementState.renameStatus !== 'pending';
        query('#RollbackSelectedButton').disabled = renameCandidatesBusy() || fontManagementState.renameStatus !== 'renamed';
        // Pending files can be renamed and renamed files rolled back; the other lists only show outcomes.
        query('#NormalizeSelectedButton').hidden = fontManagementState.renameStatus !== 'pending';
        query('#RollbackSelectedButton').hidden = fontManagementState.renameStatus !== 'renamed';
        query('#RenameActions').hidden = fontManagementState.renameStatus !== 'pending' && fontManagementState.renameStatus !== 'renamed';
    }

    function renderNamingEvidence(parent, item) {
        var strings = currentStrings();
        appendDetail(parent, 'SHA-256', item.sha256);
        appendDetail(parent, strings.sourceRoot, item.sourceRoot);
        var evidence = item.namingEvidence || { fields: [], selections: [] };
        var fields = new Map();
        (evidence.fields || []).forEach(function (field) {
            if (!fields.has(field.name)) fields.set(field.name, new Map());
            var key = JSON.stringify([field.value == null ? null : field.value, field.source || '', field.nameId == null ? null : field.nameId, field.faceIndex == null ? null : field.faceIndex, field.missingReason || null]);
            fields.get(field.name).set(key, field);
        });
        fields.forEach(function (observations, name) {
            var values = Array.from(observations.values()).map(function (field) {
                var source = (strings.evidenceSources[field.source] || field.source || '')
                    + (field.nameId == null ? '' : ' · Name ID ' + field.nameId)
                    + (field.faceIndex == null ? '' : ' · FaceIndex ' + field.faceIndex);
                var value = field.value == null ? strings.notAvailable : field.value === '' ? strings.namingEmptyValue : field.value;
                var reason = field.missingReason ? namingErrorText(field.missingReason)
                    : field.value === '' ? strings.namingIntentionalEmpty : '';
                return value + '\n' + source + (reason ? '\n' + reason : '');
            });
            appendDetail(parent, '{' + name + '}', values.join('\n\n'));
        });
        var selections = new Map();
        (evidence.selections || []).forEach(function (selection) {
            selections.set(JSON.stringify([selection.faceIndex, selection.kind, selection.detail]), selection);
        });
        if (selections.size) {
            appendDetail(parent, strings.namingSelections, Array.from(selections.values()).map(function (selection) {
                return (strings.selectionKinds[selection.kind] || selection.kind)
                    + (selection.faceIndex == null ? '' : ' · FaceIndex ' + selection.faceIndex)
                    + (selection.detail ? '\n' + namingErrorText(selection.detail) : '');
            }).join('\n\n'));
        }
        var versions = Array.from((fields.get('version') || new Map()).values());
        var version = versions.find(function (field) { return field.faceIndex == null; }) || versions[0];
        appendDetail(parent, strings.namingVersionAvailable, version
            ? version.missingReason ? namingErrorText(version.missingReason) : version.value || strings.notAvailable
            : strings.notAvailable);
        appendDetail(parent, strings.collisionFingerprint, item.collisionFingerprint || strings.namingFingerprintUnused);
    }

    function loadRenameDirectories(batchId, rows) {
        return getFontJson('rename/batches/' + batchId + '/directories').then(function (records) {
            clearElement(rows);
            (records || []).forEach(function (record) {
                var card = appendElement(rows, 'div', 'fontRenameCard');
                var path = appendElement(card, 'div', 'fontPathBlock');
                appendElement(path, 'span', 'fontPathLabel', currentStrings().directoryResults);
                appendElement(path, 'span', 'fontPathFull', record.path || currentStrings().notAvailable);
                appendDetail(card, currentStrings().statusColumn, localizedEnumName(record.status, ['Planned', 'Completed', 'Retained', 'Warning'], currentStrings().directoryStatuses));
                if (record.error) appendDetail(card, currentStrings().errorColumn, namingErrorText(record.error));
            });
        }).catch(function (error) { rows.textContent = isAbortError(error) ? '' : errorMessage(error); });
    }

    var renameStatusNames = ['Pending', 'Moving', 'Temporary', 'Renamed', 'RollingBack', 'RolledBack', 'DestinationOccupied', 'EvidenceDrift', 'InUse', 'Skipped', 'FailedIo'];

    // The cards on the current rename page, each with what decides and shows its selection.
    var renameCards = [];

    function updateRenameSelection() {
        var strings = currentStrings();
        var selectable = renameCards.filter(function (card) { return card.canSelect(); });
        var button = query('#RenameSelectPageButton');
        button.disabled = !selectable.length;
        setElementText(button, selectable.length && selectable.every(function (card) { return fontManagementState.renameFileIds.has(card.key); })
            ? strings.deselectPage : strings.selectPage);
        setElementText('#RenameSelectionStatus', formatText(strings.selectedItemsStatus, fontManagementState.renameFileIds.size));
    }

    function renderRenameItems(items) {
        var strings = currentStrings();
        var list = query('#FontRenameRows');
        clearElement(list);
        renameCards = [];
        (items || []).forEach(function (row) {
            var item = row.item;
            var oldParts = String(item.oldPath || '').split(/[\\/]/);
            var newParts = String(item.newPath || '').split(/[\\/]/);
            var oldName = oldParts[oldParts.length - 1];
            var card = document.createElement('article');
            card.className = 'fontRenameCard';
            var header = appendElement(card, 'div', 'fontCardHeader');
            function canSelect() {
                return !renameCandidatesBusy() && (row.canExecute && fontManagementState.renameCurrent || row.canRollback);
            }
            // The header is the toggle button. The card holds disclosures, which must not sit inside a button role,
            // so the card itself only takes pointer clicks and shows the selection.
            function updateSelection() {
                var selectable = canSelect();
                if (!selectable) fontManagementState.renameFileIds.delete(row.key);
                var selected = fontManagementState.renameFileIds.has(row.key);
                card.className = 'fontRenameCard' + (selectable ? ' fontRenameCard--selectable' : '') + (selected ? ' fontRenameCard--selected' : '');
                header.setAttribute('role', 'button');
                header.setAttribute('aria-label', strings.selectColumn + ' ' + (oldName || formatText(strings.fileNumber, item.fileId)));
                header.setAttribute('aria-pressed', String(selected));
                header.setAttribute('aria-disabled', String(!selectable));
                header.tabIndex = selectable ? 0 : -1;
            }
            function toggleSelection() {
                if (!canSelect()) return;
                if (fontManagementState.renameFileIds.has(row.key)) fontManagementState.renameFileIds.delete(row.key);
                else fontManagementState.renameFileIds.add(row.key);
                updateSelection();
                updateRenameSelection();
            }
            renameCards.push({ key: row.key, canSelect: canSelect, updateSelection: updateSelection });
            card.addEventListener('click', function (event) {
                if (event.target.closest('summary, button, a, input, select, textarea')) return;
                toggleSelection();
            });
            header.addEventListener('keydown', function (event) {
                if (event.target !== header || (event.key !== 'Enter' && event.key !== ' ') || !canSelect()) return;
                event.preventDefault();
                toggleSelection();
            });
            updateSelection();
            // Drawn as a checkbox but only decoration: the header around it is the button that holds the state.
            appendElement(header, 'span', 'fontSelectMark').setAttribute('aria-hidden', 'true');
            appendElement(header, 'h3', 'fontCardTitle', oldName || formatText(strings.fileNumber, item.fileId));
            appendBadge(header, localizedEnumName(item.status, renameStatusNames, strings.renameStatuses), !!item.error);
            appendElement(header, 'span', 'fontCardMeta', formatText(strings.fileNumber, item.fileId));
            // The title is the current name, so the body shows only where it goes: the target name, and the folder,
            // once when the file stays in it or as a move when the folder template changes it.
            var change = appendElement(card, 'div', 'fontRenameChange');
            var newName = item.newPath ? newParts[newParts.length - 1] : '';
            var target = appendElement(change, 'div', 'fontRenameTarget' + (newName ? '' : ' fontRenameTarget--missing'));
            appendElement(target, 'span', 'fontRenameArrow', '→').setAttribute('aria-hidden', 'true');
            appendElement(target, 'span', '', newName ? labelled(strings.targetFilename, newName) : strings.renameTargetMissing);
            var oldDirectory = oldParts.slice(0, -1).join('/') || item.sourceRoot || '';
            var newDirectory = item.newPath ? newParts.slice(0, -1).join('/') : oldDirectory;
            appendElement(change, 'div', 'fontRenameDirectory', newDirectory === oldDirectory
                ? labelled(strings.directoryLabel, oldDirectory || strings.notAvailable)
                : labelled(strings.originalDirectory, oldDirectory || strings.notAvailable) + '  →  ' + labelled(strings.targetDirectory, newDirectory || strings.notAvailable));
            if (item.error) {
                var skipped = enumName(item.status, renameStatusNames) === 'Skipped';
                var reason = item.error === 'unclassifiable-or-link' && item.inspectionError
                    ? labelled(strings.renameUnclassifiableReason, formatDiagnostic(item.inspectionError))
                    : namingErrorText(item.error);
                appendElement(card, 'p', 'fontDiagnostic', labelled(skipped ? strings.renameSkipReason : strings.errorColumn, reason));
            }
            var details = appendDisclosure(card, strings.showNamingDetails, 'fontDisclosure');
            var evidence = appendElement(details, 'div', 'fontDetailContent fontDetailGrid');
            renderNamingEvidence(evidence, item);
            appendDetail(evidence, strings.overviewGeneration, row.generationId);
            if (row.maintenanceBatchId) {
                appendDetail(evidence, strings.batchColumn, row.maintenanceBatchId);
                var directories = appendDisclosure(card, strings.directoryResults);
                var results = appendElement(directories, 'div');
                onFirstOpen(directories, function () { loadRenameDirectories(row.maintenanceBatchId, results); });
            }
            list.appendChild(card);
        });
        updateRenameSelection();
        renderPager(fontPagers.renameItems);
        setViewState('#FontRenameState', fontManagementState.renameItemTotal ? 'ready' : 'empty', fontManagementState.renameItemTotal ? '' : strings.emptyState);
    }

    function renameCandidatesBusy() {
        var state = fontManagementState.renameCandidateState;
        return !!state && (state.status === 'pending' || state.status === 'running');
    }

    function isRenamePageVisible() {
        return !fontManagementState.pageHidden && fontManagementState.activeView === 'rename'
            && query('#FontManagementPanel').hidden !== true;
    }

    function stopRenamePolling() {
        if (fontManagementState.renamePollTimer !== null) window.clearTimeout(fontManagementState.renamePollTimer);
        fontManagementState.renamePollTimer = null;
    }

    function cancelRenamePageRead() {
        stopRenamePolling();
        fontManagementState.renameLoadId++;
        if (fontManagementState.renameReadAbort) fontManagementState.renameReadAbort.abort();
        fontManagementState.renameReadAbort = null;
        fontManagementState.renameContext = null;
        fontManagementState.renameCurrent = false;
        fontManagementState.renameFileIds.clear();
        query('#NormalizeSelectedButton').disabled = true;
    }

    function renderRenameCandidateState(candidateState, blockReason) {
        var strings = currentStrings();
        var status = candidateState && candidateState.status;
        var labels = {
            pending: strings.renameCandidatesPending, running: strings.renameCandidatesRunning,
            ready: strings.renameCandidatesReady, stale: strings.renameCandidatesStale, failed: strings.renameCandidatesFailed
        };
        var message = labels[status] || (fontManagementState.renameCanRefresh ? strings.renameCandidatesPending : strings.renameCandidatesNeedAnalysis);
        if (candidateState && candidateState.generatedUtc) message += ' · ' + formatText(strings.renameCandidatesGenerated, formatDate(candidateState.generatedUtc));
        if (candidateState && candidateState.error) message += ' · ' + candidateState.error;
        else if (blockReason && status !== 'pending' && status !== 'running') message += ' · ' + blockReason;
        setElementText('#RenameContextValidity', message);
        query('#RefreshRenameCandidatesButton').disabled = !fontManagementState.renameCanRefresh
            || fontManagementState.renameRefreshInFlight || renameCandidatesBusy();
    }

    function scheduleRenameCandidatePoll() {
        stopRenamePolling();
        if (!isRenamePageVisible() || !fontManagementState.renameCanRefresh) return;
        var state = fontManagementState.renameCandidateState;
        var stale = !state || state.status === 'stale';
        if (stale && !fontManagementState.renameStalePollUntil) fontManagementState.renameStalePollUntil = Date.now() + 15000;
        if (!stale) fontManagementState.renameStalePollUntil = 0;
        if (!renameCandidatesBusy() && !(stale && Date.now() < fontManagementState.renameStalePollUntil)) return;
        fontManagementState.renamePollTimer = window.setTimeout(function () {
            fontManagementState.renamePollTimer = null;
            if (isRenamePageVisible()) return readFontRename(true);
        }, Math.min(firstOperationPollDelay * Math.pow(2, fontManagementState.renamePollFailures), longestOperationPollDelay));
    }

    function queueRenameCandidateRefresh() {
        if (fontManagementState.renameRefreshInFlight) return Promise.resolve(null);
        cancelRenamePageRead();
        fontManagementState.renameRefreshInFlight = true;
        fontManagementState.renameRefreshKey = fontManagementState.renameRefreshKey || createIdempotencyKey();
        renderRenameRules();
        renderRenameItems(fontManagementState.renameRows);
        renderRenameCandidateState(fontManagementState.renameCandidateState, null);
        return postFontJson('operations/refresh-rename-candidates', { idempotencyKey: fontManagementState.renameRefreshKey }).then(function (operation) {
            fontManagementState.renameRefreshKey = null;
            fontManagementState.renameRefreshInFlight = false;
            showOperation(operation);
            fontManagementState.renameCandidateState = { status: 'pending', operationRequestId: operation.id };
            renderRenameRules();
            renderRenameItems(fontManagementState.renameRows);
            renderRenameCandidateState(fontManagementState.renameCandidateState, null);
            if (isRenamePageVisible()) return loadFontRename();
            return operation;
        }).catch(function (error) {
            fontManagementState.renameRefreshInFlight = false;
            renderRenameCandidateState(fontManagementState.renameCandidateState, null);
            setOperationNotice(formatText(currentStrings().operationError, errorMessage(error)));
            return null;
        });
    }

    function loadFontRename() {
        return readFontRename(false);
    }

    // A poll re-reads the same status and page, so it keeps the selections whose rows are still there and selectable
    // (such as rollback history) instead of starting over; any other read starts with nothing selected.
    function readFontRename(poll) {
        stopRenamePolling();
        if (fontManagementState.renameReadAbort) fontManagementState.renameReadAbort.abort();
        var controller = new AbortController();
        fontManagementState.renameReadAbort = controller;
        var loadId = ++fontManagementState.renameLoadId;
        var status = fontManagementState.renameStatus;
        var page = fontManagementState.renameItemPage;
        if (!poll) {
            fontManagementState.renameFileIds.clear();
            fontManagementState.renamePollFailures = 0;
        }
        query('#NormalizeSelectedButton').disabled = true;
        if (!poll) setViewState('#FontRenameState', 'loading', currentStrings().loadingState);
        return authenticatedFetch('rename/items', { method: 'GET', signal: controller.signal },
            { status: status, page: page, pageSize: fontPageSize() }).then(readResponseJson).then(function (result) {
            if (loadId !== fontManagementState.renameLoadId || status !== fontManagementState.renameStatus || page !== fontManagementState.renameItemPage) return;
            fontManagementState.renamePollFailures = 0;
            // Work that finished can shrink the list below the page being shown; show its new last page instead.
            var lastPage = pageCount(Number(result.totalCount || 0));
            if (!(result.items || []).length && page > lastPage) {
                fontManagementState.renameItemPage = lastPage;
                return readFontRename(poll);
            }
            fontManagementState.renameCandidateState = result.candidateState || null;
            fontManagementState.renameCanRefresh = result.canRefreshCandidates !== false;
            fontManagementState.renameContext = result.current || null;
            fontManagementState.renameCurrent = !!result.current && (!result.candidateState || result.candidateState.status === 'ready');
            fontManagementState.renameRows = result.items || [];
            fontManagementState.renameItemTotal = Number(result.totalCount || 0);
            var keys = new Set(fontManagementState.renameRows.map(function (row) { return row.key; }));
            Array.from(fontManagementState.renameFileIds).forEach(function (key) {
                if (!keys.has(key)) fontManagementState.renameFileIds.delete(key);
            });
            renderRenameRules();
            renderRenameItems(fontManagementState.renameRows);
            renderRenameCandidateState(fontManagementState.renameCandidateState, result.blockReason);
            scheduleRenameCandidatePoll();
        }).catch(function (error) {
            if (loadId !== fontManagementState.renameLoadId || isAbortError(error)) return;
            // Like an operation that is followed, a failed poll is tried again on a growing delay, and the rows stay.
            if (poll && ++fontManagementState.renamePollFailures < operationPollFailureLimit) {
                scheduleRenameCandidatePoll();
                return;
            }
            fontManagementState.renameContext = null;
            fontManagementState.renameCurrent = false;
            fontManagementState.renameRows = [];
            fontManagementState.renameFileIds.clear();
            renderRenameRules();
            setViewState('#FontRenameState', 'error', formatText(currentStrings().errorState, errorMessage(error)));
        }).finally(function () {
            if (loadId === fontManagementState.renameLoadId) fontManagementState.renameReadAbort = null;
        });
    }

    function renderDatabase(health, samples) {
        var strings = currentStrings();
        var values = query('#FontDatabaseValues');
        var body = query('#FontPerformanceRows');
        clearElement(values);
        clearElement(body);
        appendDefinition(values, strings.databaseSchema, health.schemaVersion == null ? strings.notAvailable : health.schemaVersion);
        appendDefinition(values, strings.databaseJournal, health.journalMode || strings.notAvailable);
        appendDefinition(values, strings.databaseSize, health.size == null ? strings.notAvailable : formatBytes(health.size));
        appendDefinition(values, strings.databaseRecovery, health.recoveredCorruptDatabasePath || strings.notAvailable, health.recoveredCorruptDatabasePath ? 'wide' : '');
        appendDefinition(values, strings.databaseChecked, formatDate(health.checkedUtc));
        // A database that was found corrupt and replaced is worth seeing without opening the technical details.
        if (health.recoveredCorruptDatabasePath) query('#FontDatabaseSummary').open = true;
        (samples || []).forEach(function (sample) {
            var row = appendElement(body, 'tr');
            createTextCell(row, phaseName(sample.phase));
            createTextCell(row, formatDuration(sample.duration));
            createTextCell(row, formatNumber(sample.itemCount));
            createTextCell(row, formatNumber(sample.reusedCount));
            createTextCell(row, formatDate(sample.recordedUtc));
        });
        if (!samples || !samples.length) {
            var emptyRow = appendElement(body, 'tr');
            var emptyCell = createTextCell(emptyRow, strings.emptyState);
            emptyCell.colSpan = 5;
        }
    }

    function isMissingViewVisible() {
        return !fontManagementState.pageHidden && fontManagementState.activeView === 'missing'
            && query('#FontManagementPanel').hidden !== true;
    }

    function stopMissingPolling() {
        if (fontManagementState.missingPollTimer !== null) window.clearTimeout(fontManagementState.missingPollTimer);
        fontManagementState.missingPollTimer = null;
    }

    // Follows a running check while its view is shown; like an operation that is followed, failed reads slow it down.
    function scheduleMissingPoll() {
        stopMissingPolling();
        if (!isMissingViewVisible()) return;
        fontManagementState.missingPollTimer = window.setTimeout(function () {
            fontManagementState.missingPollTimer = null;
            if (isMissingViewVisible()) return readMissingFonts(true);
        }, Math.min(firstOperationPollDelay * Math.pow(2, fontManagementState.missingPollFailures), longestOperationPollDelay));
    }

    function missingFontsStateText(report) {
        var strings = currentStrings();
        if (report.isRunning) {
            return report.totalVideoCount
                ? formatText(strings.missingRunning, formatNumber(report.checkedVideoCount), formatNumber(report.totalVideoCount))
                : strings.missingStarting;
        }
        var parts = [];
        if (report.hasFailed) parts.push(strings.missingFailed);
        if (report.generatedUtc) {
            parts.push(formatText(report.fonts.totalCount ? strings.missingSummary : strings.missingNone,
                formatDate(report.generatedUtc), formatNumber(report.subtitleCount), formatNumber(report.affectedVideoCount)));
            if (report.unreadableSubtitleCount) parts.push(formatText(strings.missingUnreadable, formatNumber(report.unreadableSubtitleCount)));
            if (report.isStale) parts.push(strings.missingStale);
        } else if (!report.hasFailed) {
            parts.push(strings.missingNever);
        }
        // Chinese sentences follow each other without a space.
        return parts.join(fontManagementState.locale === 'zh' ? '' : ' ');
    }

    function appendMissingCharacters(parent, font) {
        var strings = currentStrings();
        var block = appendElement(parent, 'div', 'fontPathBlock fontMissingBlock');
        appendElement(block, 'span', 'fontPathLabel', strings.missingCharacters);
        var list = appendElement(block, 'div', 'fontMissingCharacters');
        (font.characters || []).forEach(function (character) {
            var item = appendElement(list, 'span', 'fontMissingCharacter');
            appendElement(item, 'span', 'fontMissingGlyph', String.fromCodePoint(character));
            appendElement(item, 'span', 'fontMissingCode', 'U+' + character.toString(16).toUpperCase().padStart(4, '0'));
        });
        var more = font.characterCount - (font.characters || []).length;
        if (more > 0) appendElement(block, 'span', 'fontPathFull', formatText(strings.missingMoreCharacters, formatNumber(more)));
    }

    // Adds one page of the affected videos, and a button for the next page while there is one.
    function loadMissingFontVideos(target, font, page) {
        var status = appendElement(target, 'p', 'fontCardMeta', currentStrings().loadingState);
        return getFontJson('missing-fonts/videos', { fontName: font.fontName, isFound: font.isFound, page: page, pageSize: maximumFontPageSize }).then(function (result) {
            target.removeChild(status);
            (result.items || []).forEach(function (video) {
                var row = appendElement(target, 'div', 'fontMissingVideo');
                var link = appendElement(row, 'a', 'fontMissingVideoName', video.name || currentStrings().notAvailable);
                link.href = '#/details?id=' + encodeURIComponent(video.id);
                appendElement(row, 'span', 'fontPathFull', (video.subtitles || []).join(' · '));
            });
            var left = result.totalCount - result.page * result.pageSize;
            if (left <= 0) return;
            var more = appendElement(target, 'button', 'raised emby-button', formatText(currentStrings().missingMoreVideos, formatNumber(left)));
            more.type = 'button';
            more.addEventListener('click', function () {
                target.removeChild(more);
                return loadMissingFontVideos(target, font, page + 1);
            });
        }).catch(function (error) {
            setElementText(status, isAbortError(error) ? '' : formatText(currentStrings().errorState, errorMessage(error)));
        });
    }

    function renderMissingFonts(fonts) {
        var strings = currentStrings();
        var rows = query('#FontMissingRows');
        clearElement(rows);
        fonts.forEach(function (font) {
            var card = appendElement(rows, 'article', 'fontReportCard');
            var header = appendElement(card, 'div', 'fontCardHeader');
            appendElement(header, 'h3', 'fontCardTitle', font.fontName);
            appendBadge(header, font.isFound ? formatText(strings.missingLacksCharacters, formatNumber(font.characterCount)) : strings.missingNotFound, true);
            var meta = [formatText(strings.missingVideoCount, formatNumber(font.videoCount))];
            if (!font.isFound) meta.push(formatText(strings.missingUsedCharacters, formatNumber(font.characterCount)));
            appendElement(header, 'span', 'fontCardMeta', meta.join(' · '));
            if (font.isFound) {
                var grid = appendElement(card, 'div', 'fontPathGrid');
                (font.matchedPaths || []).forEach(function (path) { appendPath(grid, strings.missingMatchedFont, path); });
                appendMissingCharacters(grid, font);
            }
            var details = appendDisclosure(card, strings.missingVideos, 'fontDisclosure');
            var content = appendElement(details, 'div', 'fontDetailContent');
            onFirstOpen(details, function () { return loadMissingFontVideos(content, font, 1); });
        });
    }

    function loadMissingFonts() {
        return readMissingFonts(false);
    }

    // A poll changes only the progress until the check ends, so an opened list of videos stays open meanwhile.
    function readMissingFonts(poll) {
        stopMissingPolling();
        var loadId = ++fontManagementState.missingLoadId;
        if (!poll) {
            fontManagementState.missingPollFailures = 0;
            setViewState('#FontMissingState', 'loading', currentStrings().loadingState);
        }
        return getFontJson('missing-fonts', { page: fontManagementState.missingPage, pageSize: fontPageSize() }).then(function (report) {
            if (loadId !== fontManagementState.missingLoadId) return;
            fontManagementState.missingPollFailures = 0;
            // A new report can be shorter than the page being shown; show its last page instead.
            var lastPage = pageCount(report.fonts.totalCount);
            if (fontManagementState.missingPage > lastPage) {
                fontManagementState.missingPage = lastPage;
                return readMissingFonts(poll);
            }
            showMissingFonts(report, poll);
        }).catch(function (error) {
            if (loadId !== fontManagementState.missingLoadId || isAbortError(error)) return;
            if (poll && ++fontManagementState.missingPollFailures < operationPollFailureLimit) {
                scheduleMissingPoll();
                return;
            }
            query('#CheckMissingFontsButton').disabled = false;
            setViewState('#FontMissingState', 'error', formatText(currentStrings().errorState, errorMessage(error)));
        });
    }

    function showMissingFonts(report, keepRows) {
        query('#CheckMissingFontsButton').disabled = report.isRunning;
        setViewState('#FontMissingState', report.isRunning ? 'loading' : 'ready', missingFontsStateText(report));
        if (!keepRows || !report.isRunning) {
            fontManagementState.missingTotal = report.fonts.totalCount;
            query('#MissingPageControls').hidden = report.fonts.totalCount === 0;
            renderMissingFonts(report.fonts.items || []);
            renderPager(fontPagers.missing);
        }
        if (report.isRunning) scheduleMissingPoll();
    }

    function checkMissingFonts() {
        var loadId = ++fontManagementState.missingLoadId;
        stopMissingPolling();
        query('#CheckMissingFontsButton').disabled = true;
        return postFontJson('missing-fonts/check', {}).then(function (report) {
            if (loadId !== fontManagementState.missingLoadId) return;
            fontManagementState.missingPollFailures = 0;
            setViewState('#FontMissingState', 'loading', missingFontsStateText(report));
            scheduleMissingPoll();
        }).catch(function (error) {
            if (loadId !== fontManagementState.missingLoadId) return;
            query('#CheckMissingFontsButton').disabled = false;
            setViewState('#FontMissingState', 'error', formatText(currentStrings().errorState, errorMessage(error)));
        });
    }

    function loadActiveFontView() {
        switch (fontManagementState.activeView) {
            case 'missing': return loadMissingFonts();
            case 'analysis': return loadFontAnalysis();
            case 'quarantine': return loadFontQuarantine();
            case 'rename': return loadFontRename();
            default: return loadFontOverview();
        }
    }

    function showFontView(viewName) {
        if (viewName !== 'rename') cancelRenamePageRead();
        if (viewName !== 'missing') stopMissingPolling();
        fontManagementState.activeView = viewName;
        queryAll('[data-font-view]').forEach(function (view) {
            view.hidden = view.getAttribute('data-font-view') !== viewName;
        });
        queryAll('[data-font-tab]').forEach(function (button) {
            setTabSelected(button, button.getAttribute('data-font-tab') === viewName);
        });
        loadActiveFontView();
    }

    function showMainTab(tabName) {
        var settings = tabName === 'settings';
        if (settings) {
            cancelRenamePageRead();
            stopMissingPolling();
        }
        query('#GeneralSettingsPanel').hidden = !settings;
        query('#FontManagementPanel').hidden = settings;
        setTabSelected(query('#GeneralSettingsTab'), settings);
        setTabSelected(query('#FontManagementTab'), !settings);
        if (!settings) loadActiveFontView();
    }

    function applyLocalization(locale) {
        var lang = (locale && locale.toLowerCase().startsWith('zh')) ? 'zh' : 'en';
        fontManagementState.locale = lang;
        var strings = i18nStrings[lang];
        if (!strings) return;

        queryAll('[data-i18n]').forEach(function(el) {
            var key = el.getAttribute('data-i18n');
            if (strings[key]) {
                el.textContent = strings[key];
            }
        });
        queryAll('#ReportRelationshipFilter option').forEach(function (option) {
            if (option.value) option.textContent = strings.relationshipLabels[option.value] || option.textContent;
        });
        queryAll('#ReportActionFilter option').forEach(function (option) {
            if (option.value) option.textContent = strings.actionLabels[option.value] || option.textContent;
        });
        updateFilterSummary();
    }

    // Narrow screens fold the report filters, so their summary says how many applied filters are in effect.
    function updateFilterSummary() {
        var filters = fontManagementState.reportFilters;
        var active = Object.keys(filters).filter(function (name) { return filters[name] && filters[name] !== 'all'; }).length;
        var strings = currentStrings();
        setElementText('#ReportFilterSummary', active ? formatText(strings.filterPanelActive, active) : strings.filterPanel);
    }

    // The filters start folded on narrow screens and are always unfolded on wide ones, where their summary is hidden.
    var narrowScreen = window.matchMedia ? window.matchMedia('(max-width: 600px)') : null;
    if (narrowScreen) {
        query('#ReportFilterPanel').open = !narrowScreen.matches;
        narrowScreen.addEventListener('change', function (event) {
            if (!event.matches) query('#ReportFilterPanel').open = true;
        }, { signal: pageLifetime.signal });
    }

    // A hidden field is also disabled, so a value it cannot show never blocks saving the form.
    function updateModeVisibility() {
        var sup = query('#SubtitleMode').value === '1';
        query('#SupOptions').style.display = sup ? '' : 'none';
        query('#AssToSupFrameRate').disabled = !sup;
    }

    function updatePrefetchVisibility() {
        var prefetch = !!query('#EnablePrefetchSubsetting').checked;
        query('#PrefetchOptions').style.display = prefetch ? '' : 'none';
        query('#PrefetchTriggerPercent').disabled = !prefetch;
    }

    query('#SubtitleMode').addEventListener('change', updateModeVisibility);
    query('#EnablePrefetchSubsetting').addEventListener('change', updatePrefetchVisibility);

    queryAll('[data-main-tab]').forEach(function (button) {
        button.addEventListener('click', function () {
            showMainTab(button.getAttribute('data-main-tab'));
        });
    });

    queryAll('[data-font-tab]').forEach(function (button) {
        button.addEventListener('click', function () {
            showFontView(button.getAttribute('data-font-tab'));
        });
    });

    query('#AnalysisBatchSelect').addEventListener('change', function (event) {
        var option = event.target.options[event.target.selectedIndex];
        var batch = option && option.dataset.batch ? JSON.parse(option.dataset.batch) : null;
        setAnalysisBatch(batch && batch.id === Number(event.target.value) ? batch : null);
        fontManagementState.analysisBatchPicked = fontManagementState.analysisBatchId !== null
            && fontManagementState.analysisBatchId !== fontManagementState.latestAnalysisId;
        fontManagementState.reportPage = 1;
        updateReportSelection();
        loadAnalysisReports();
    });

    fontManagementState.reportFilters = readReportFilters();
    query('#ReportApplyFilters').addEventListener('click', function () {
        fontManagementState.reportFilters = readReportFilters();
        fontManagementState.reportPage = 1;
        updateFilterSummary();
        return loadAnalysisReports();
    });

    bindPager(fontPagers.report, loadAnalysisReports);
    bindPager(fontPagers.quarantine, loadFontQuarantine);
    bindPager(fontPagers.renameItems, loadFontRename);
    bindPager(fontPagers.missing, loadMissingFonts);

    query('#RefreshQuarantineButton').addEventListener('click', loadFontQuarantine);

    ['quarantined', 'pending', 'failed'].forEach(function (status) {
        var id = '#Quarantine' + status.charAt(0).toUpperCase() + status.slice(1) + 'Tab';
        query(id).addEventListener('click', function () {
            fontManagementState.quarantineStatus = status;
            fontManagementState.quarantinePage = 1;
            loadFontQuarantine();
        });
    });

    ['pending', 'skipped', 'failed', 'renamed', 'rolledback'].forEach(function (status) {
        query('#RenameStatus-' + status).addEventListener('click', function () {
            fontManagementState.renameStatus = status;
            fontManagementState.renameItemPage = 1;
            fontManagementState.renameFileIds.clear();
            ['pending', 'skipped', 'failed', 'renamed', 'rolledback'].forEach(function (view) {
                query('#RenameStatus-' + view).setAttribute('aria-selected', String(view === status));
            });
            return loadFontRename();
        });
    });

    query('#AnalyzeFontsButton').addEventListener('click', function () {
        return queueOperation('operations/analyze', {}).then(reloadAfterAnalysis);
    });

    // The overview that offers the export describes the latest analysis, whichever batch the report shows.
    query('#ExportAnalysisButton').addEventListener('click', function () {
        var batchId = fontManagementState.latestAnalysisId;
        if (!batchId) {
            setOperationNotice(currentStrings().emptyState);
            return;
        }
        authenticatedFetch('export', { method: 'GET' }, { analysisBatchId: batchId }).then(function (response) {
            return response.ok ? response.blob() : readResponseJson(response);
        }).then(function (blob) {
            var url = URL.createObjectURL(blob);
            var link = document.createElement('a');
            link.href = url;
            link.download = 'font-analysis-' + batchId + '.json';
            document.body.appendChild(link);
            link.click();
            document.body.removeChild(link);
            URL.revokeObjectURL(url);
            setOperationNotice(formatText(currentStrings().exportComplete, batchId));
        }).catch(function (error) {
            setOperationNotice(formatText(currentStrings().errorState, errorMessage(error)));
        });
    });

    // Each "select page" button selects every selectable item on its page, or clears them when all are selected.
    query('#ReportSelectPageButton').addEventListener('click', function () {
        toggleReportFiles(reportPageFileIds());
    });

    query('#QuarantineSelectPageButton').addEventListener('click', function () {
        var all = quarantineCheckboxes.length && quarantineCheckboxes.every(function (entry) { return entry.checkbox.checked; });
        quarantineCheckboxes.forEach(function (entry) { selectQuarantineItem(entry, !all); });
        updateQuarantineSelection();
    });

    query('#RenameSelectPageButton').addEventListener('click', function () {
        var cards = renameCards.filter(function (card) { return card.canSelect(); });
        var all = cards.length && cards.every(function (card) { return fontManagementState.renameFileIds.has(card.key); });
        cards.forEach(function (card) {
            if (all) fontManagementState.renameFileIds.delete(card.key);
            else fontManagementState.renameFileIds.add(card.key);
            card.updateSelection();
        });
        updateRenameSelection();
    });

    query('#ClearReportSelectionButton').addEventListener('click', function () {
        fontManagementState.selectedFileIds.clear();
        updateReportSelection();
    });

    query('#QuarantineSelectedButton').addEventListener('click', function () {
        var selected = Array.from(fontManagementState.selectedFileIds).sort(function (left, right) { return left - right; });
        if (fontManagementState.quarantineInFlight) return;
        if (!fontManagementState.analysisBatchId || !selected.length || !fontManagementState.analysisBatch || fontManagementState.analysisBatch.isCurrent !== true) {
            setOperationNotice(currentStrings().selectRequired);
            return;
        }
        return queueQuarantine('operations/quarantine', {
            batchId: fontManagementState.analysisBatchId,
            selectedFileIds: selected
        }, selected);
    });

    query('#QuarantineAllVerifiedButton').addEventListener('click', confirmAllVerified);

    query('#RestoreSelectedButton').addEventListener('click', function () {
        var selected = Array.from(fontManagementState.quarantineSelections.values());
        if (!selected.length) {
            setOperationNotice(currentStrings().selectRequired);
            return;
        }
        return queueByBatch('operations/restore', selected).then(function () {
            loadActiveOperations();
            return loadFontQuarantine();
        });
    });

    query('#PurgeExpiredButton').addEventListener('click', function () {
        if (!window.confirm(currentStrings().confirmPurge)) return;
        return queueOperation('operations/purge', {}).then(function () { return loadFontQuarantine(); });
    });

    query('#NormalizeSelectedButton').addEventListener('click', function () {
        var context = fontManagementState.renameContext;
        var selected = fontManagementState.renameRows.filter(function (row) { return row.canExecute && fontManagementState.renameFileIds.has(row.key); }).map(function (row) { return row.fileId; }).sort(function (left, right) { return left - right; });
        if (!context || !selected.length) { setOperationNotice(currentStrings().selectRequired); return; }
        return queueOperation('operations/normalize-names', {
            generationId: context.generationId,
            analysisBatchId: context.analysisBatchId,
            ruleFingerprint: context.ruleFingerprint,
            selectedFileIds: selected
        }).then(function () {
            loadActiveOperations();
            return loadFontRename();
        });
    });

    query('#RollbackSelectedButton').addEventListener('click', function () {
        var selected = fontManagementState.renameRows.filter(function (row) {
            return row.canRollback && fontManagementState.renameFileIds.has(row.key);
        }).map(function (row) { return { batchId: row.maintenanceBatchId, fileId: row.fileId }; });
        if (!selected.length) { setOperationNotice(currentStrings().selectRequired); return; }
        return queueByBatch('operations/rename-rollback', selected).then(function () {
            loadActiveOperations();
            return loadFontRename();
        });
    });

    query('#RefreshRenameCandidatesButton').addEventListener('click', queueRenameCandidateRefresh);

    query('#ResetFontNameTemplateButton').addEventListener('click', function () {
        return validateNamingRules().then(function () {
            query('#txtFontFileNameTemplate').value = fontManagementState.namingDefault;
            return validateNamingRules();
        }).catch(function (error) { setElementText('#FontNamingValidation', errorMessage(error)); });
    });

    query('#CopyDefaultFontNameTemplateButton').addEventListener('click', function () {
        return validateNamingRules().then(function () {
            if (window.navigator && window.navigator.clipboard) return window.navigator.clipboard.writeText(fontManagementState.namingDefault);
            query('#DefaultFontNameTemplate').value = fontManagementState.namingDefault;
            query('#DefaultFontNameTemplate').hidden = false;
            if (query('#DefaultFontNameTemplate').select) query('#DefaultFontNameTemplate').select();
        }).catch(function (error) { setElementText('#FontNamingValidation', errorMessage(error)); });
    });

    query('#CheckMissingFontsButton').addEventListener('click', checkMissingFonts);

    query('#RebuildDerivedDataButton').addEventListener('click', function () {
        if (!window.confirm(currentStrings().confirmRebuild)) return;
        return queueOperation('operations/rebuild-derived-data', {}).then(reloadAfterAnalysis);
    });

    // jellyfin-web 12 sends viewshow and then pageshow (src/components/viewManager/viewManager.js, onViewChange), and
    // viewhide followed by pagehide (dispatchViewEvent); each pair is handled once. A view whose slot is reused gets
    // viewdestroy (src/components/viewContainer.js, triggerDestroy).
    function hidePage() {
        pageShown = false;
        fontManagementState.pageHidden = true;
        pageReads.abort();
        pageReads = new AbortController();
        pauseOperationPolls();
        cancelRenamePageRead();
        stopMissingPolling();
    }

    function destroyPage() {
        hidePage();
        pageDestroyed = true;
        pageLifetime.abort();
        fontManagementPages.delete(view);
    }

    function showPage() {
        if (pageShown || pageDestroyed) return;
        pageShown = true;
        fontManagementState.pageHidden = false;
        showMainTab('settings');
        resumeOperationPolls();
        loadActiveOperations();
        Dashboard.showLoadingMsg();
        return Promise.all([
            ApiClient.getPluginConfiguration(AssSubsetterConfig.pluginUniqueId),
            ApiClient.getServerConfiguration()
        ]).then(function (results) {
            var config = results[0];
            var serverConfig = results[1];

            applyLocalization(serverConfig.UICulture);
            renderNamingHelp();
            query('#txtFontFileNameTemplate').value = config.FontFileNameTemplate || '';
            query('#txtFontFolderTemplate').value = config.FontFolderTemplate || '';
            query('#chkRemoveEmptyFontDirectories').checked = config.RemoveEmptyFontDirectories === true;

            var modeVal = config.SubtitleMode;
            if (modeVal === 'Subsetting' || modeVal === 0) modeVal = '0';
            if (modeVal === 'ConvertToSup' || modeVal === 1) modeVal = '1';
            if (modeVal === 'GenerateMks' || modeVal === 2) modeVal = '2';

            query('#SubtitleMode').value = modeVal || '0';
            query('#CustomFontDirectories').value = config.CustomFontDirectories || "";
            query('#ProtectedFontDirectories').value = config.ProtectedFontDirectories || "";
            query('#PreferredFontDirectories').value = config.PreferredFontDirectories || "";
            query('#MaxCacheSizeMB').value = config.MaxCacheSizeMB || AssSubsetterConfig.defaults.MaxCacheSizeMB;
            query('#FontHistoryRetentionCount').value = config.FontHistoryRetentionCount ?? AssSubsetterConfig.defaults.FontHistoryRetentionCount;
            query('#FontInventoryScanConcurrency').value = Math.max(1, config.FontInventoryScanConcurrency ?? AssSubsetterConfig.defaults.FontInventoryScanConcurrency);
            query('#FontDeepAnalysisConcurrency').value = Math.max(1, config.FontDeepAnalysisConcurrency ?? AssSubsetterConfig.defaults.FontDeepAnalysisConcurrency);
            query('#EnableScheduledFontAnalysis').checked = config.EnableScheduledFontAnalysis !== false;
            query('#EnableScheduledFontQuarantine').checked = config.EnableScheduledFontQuarantine === true;
            query('#EnableScheduledFontRenaming').checked = config.EnableScheduledFontRenaming === true;
            query('#EnableAutoScanProcessing').checked = config.EnableAutoScanProcessing !== false;
            query('#EnablePrefetchSubsetting').checked = config.EnablePrefetchSubsetting !== false;
            query('#PrefetchTriggerPercent').value = config.PrefetchTriggerPercent || AssSubsetterConfig.defaults.PrefetchTriggerPercent;
            query('#FallbackToOriginalOnError').checked = config.FallbackToOriginalOnError !== false;
            query('#AssToSupFrameRate').value = config.AssToSupFrameRate || AssSubsetterConfig.defaults.AssToSupFrameRate;
            query('#WaitForSupConversion').checked = config.WaitForSupConversion === true;
            updateModeVisibility();
            updatePrefetchVisibility();
            return validateNamingRules();
        }).catch(function (error) {
            setElementText('#FontNamingValidation', errorMessage(error));
        }).finally(function () { Dashboard.hideLoadingMsg(); });
    }

    view.addEventListener('viewshow', showPage, { signal: pageLifetime.signal });
    view.addEventListener('pageshow', showPage, { signal: pageLifetime.signal });
    view.addEventListener('viewhide', hidePage, { signal: pageLifetime.signal });
    view.addEventListener('pagehide', hidePage, { signal: pageLifetime.signal });
    view.addEventListener('viewdestroy', destroyPage, { signal: pageLifetime.signal });

    query('#AssSubsetterConfigForm').addEventListener('submit', function (e) {
        e.preventDefault();
        Dashboard.showLoadingMsg();

        return validateNamingRules().then(function (valid) {
            if (!valid) return null;
            var rules = readNamingRules();
            return ApiClient.getPluginConfiguration(AssSubsetterConfig.pluginUniqueId).then(function (config) {
                config.FontFileNameTemplate = rules.fileNameTemplate;
                config.FontFolderTemplate = rules.folderTemplate;
                config.RemoveEmptyFontDirectories = rules.removeEmptyDirectories;
                config.SubtitleMode = parseInt(query('#SubtitleMode').value || "0", 10);
                config.CustomFontDirectories = query('#CustomFontDirectories').value;
                config.ProtectedFontDirectories = query('#ProtectedFontDirectories').value;
                config.PreferredFontDirectories = query('#PreferredFontDirectories').value;
                config.MaxCacheSizeMB = parseInt(query('#MaxCacheSizeMB').value || AssSubsetterConfig.defaults.MaxCacheSizeMB, 10);
                config.FontHistoryRetentionCount = parseInt(query('#FontHistoryRetentionCount').value || AssSubsetterConfig.defaults.FontHistoryRetentionCount, 10);
                config.FontInventoryScanConcurrency = Number(query('#FontInventoryScanConcurrency').value || AssSubsetterConfig.defaults.FontInventoryScanConcurrency);
                config.FontDeepAnalysisConcurrency = Number(query('#FontDeepAnalysisConcurrency').value || AssSubsetterConfig.defaults.FontDeepAnalysisConcurrency);
                config.EnableScheduledFontAnalysis = query('#EnableScheduledFontAnalysis').checked;
                config.EnableScheduledFontQuarantine = query('#EnableScheduledFontQuarantine').checked;
                config.EnableScheduledFontRenaming = query('#EnableScheduledFontRenaming').checked;
                config.EnableAutoScanProcessing = query('#EnableAutoScanProcessing').checked;
                config.EnablePrefetchSubsetting = query('#EnablePrefetchSubsetting').checked;
                config.PrefetchTriggerPercent = parseInt(query('#PrefetchTriggerPercent').value || AssSubsetterConfig.defaults.PrefetchTriggerPercent, 10);
                config.FallbackToOriginalOnError = query('#FallbackToOriginalOnError').checked;
                config.AssToSupFrameRate = parseInt(query('#AssToSupFrameRate').value || AssSubsetterConfig.defaults.AssToSupFrameRate, 10);
                config.WaitForSupConversion = query('#WaitForSupConversion').checked;

                return ApiClient.updatePluginConfiguration(AssSubsetterConfig.pluginUniqueId, config).then(function (result) {
                    Dashboard.processPluginConfigurationUpdateResult(result);
                    setElementText('#FontNamingValidation', currentStrings().ruleSaved);
                    cancelRenamePageRead();
                    fontManagementState.renameStalePollUntil = Date.now() + 15000;
                    fontManagementState.renameCandidateState = { status: 'stale' };
                    renderRenameRules();
                    renderRenameItems(fontManagementState.renameRows);
                    renderRenameCandidateState(fontManagementState.renameCandidateState, null);
                    if (isRenamePageVisible()) loadFontRename();
                });
            });
        }).catch(function (error) {
            setElementText('#FontNamingValidation', errorMessage(error));
        }).finally(function () { Dashboard.hideLoadingMsg(); });
    });

    // Reached only through fontManagementPages, which is private to this module.
    return {
        fontManagementState: fontManagementState,
        loadActiveFontView: loadActiveFontView,
        loadAnalysisReports: loadAnalysisReports,
        loadFontAnalysis: loadFontAnalysis,
        loadFontOverview: loadFontOverview,
        loadFontQuarantine: loadFontQuarantine,
        loadFontRename: loadFontRename,
        loadMissingFonts: loadMissingFonts,
        loadGroupDetail: loadGroupDetail,
        queueRenameCandidateRefresh: queueRenameCandidateRefresh,
        renderNamingEvidence: renderNamingEvidence,
        renderNamingHelp: renderNamingHelp,
        renderRenameItems: renderRenameItems,
        renderReportEvidence: renderReportEvidence,
        validateNamingRules: validateNamingRules,
        formatDate: formatDate
    };
}

function initializeConfigPage(view) {
    if (!view) return null;
    if (!fontManagementPages.has(view)) fontManagementPages.set(view, createFontManagementPage(view));
    return fontManagementPages.get(view);
}

// jellyfin-web 12 imports this module once (src/components/viewContainer.js, setControllerClass) and calls
// `new controllerFactory.default(view, params)` once for every new page element (src/components/viewManager/viewManager.js),
// so a page that was replaced and loaded again gets its own bindings, state and timers.
export default function AssSubsetterConfigController(view) {
    initializeConfigPage(view);
}

// A host that imports the module without calling its default export still gets the page that is already in the document;
// jellyfin-web 12 later passes that same element to the default export, which then finds it bound.
initializeConfigPage(document.querySelector('#AssSubsetterConfigPage'));

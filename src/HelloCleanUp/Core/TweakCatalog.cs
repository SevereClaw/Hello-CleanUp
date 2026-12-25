using System.Collections.Generic;

namespace HelloCleanUp.Core
{
    /// <summary>
    /// Telemetry &amp; ads tweaks. Everything here is a documented setting, policy, service or task,
    /// and everything is reversible through <see cref="BackupStore"/>.
    /// Security features (Defender, SmartScreen, UAC, firewall, Windows Update) are deliberately NOT touched.
    /// </summary>
    public static class TweakCatalog
    {
        private const string CDM = @"HKCU\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
        private const string ExplorerAdv = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        private const string DataCollectionPolicy = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection";

        public static IList<Tweak> Telemetry()
        {
            return new List<Tweak>
            {
                new Tweak("telemetry-level",
                    "Минимум диагностических данных",
                    "Политика «AllowTelemetry = 0»: Windows отправляет только обязательный минимум (на Home/Pro это уровень «Необходимые»), и без имени компьютера.",
                    true,
                    RegAction.Dword(DataCollectionPolicy, "AllowTelemetry", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
                    RegAction.Dword(DataCollectionPolicy, "AllowDeviceNameInTelemetry", 0)),

                new Tweak("telemetry-service",
                    "Служба телеметрии",
                    "Отключает службы «Функциональные возможности для подключённых пользователей и телеметрия» (DiagTrack) и dmwappushservice.",
                    true,
                    new ServiceAction("DiagTrack"),
                    new ServiceAction("dmwappushservice")),

                new Tweak("telemetry-tasks",
                    "Задачи сбора данных в планировщике",
                    "Программа улучшения качества ПО, оценщик совместимости, сборщик данных диагностики диска и опросы обратной связи.",
                    true,
                    new TaskAction(@"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator"),
                    new TaskAction(@"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip"),
                    new TaskAction(@"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser"),
                    new TaskAction(@"\Microsoft\Windows\Application Experience\ProgramDataUpdater"),
                    new TaskAction(@"\Microsoft\Windows\Autochk\Proxy"),
                    new TaskAction(@"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector"),
                    new TaskAction(@"\Microsoft\Windows\Feedback\Siuf\DmClient"),
                    new TaskAction(@"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload")),

                new Tweak("advertising-id",
                    "Рекламный идентификатор",
                    "Приложения больше не получают ваш рекламный ID, а сайты — список ваших языков.",
                    true,
                    RegAction.Dword(@"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1),
                    RegAction.Dword(@"HKCU\Control Panel\International\User Profile", "HttpAcceptLanguageOptOut", 1)),

                new Tweak("tailored",
                    "Персонализированные предложения",
                    "Microsoft не использует диагностические данные, чтобы подбирать вам советы и рекламу.",
                    true,
                    RegAction.Dword(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0),
                    RegAction.Dword(@"HKCU\Software\Policies\Microsoft\Windows\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1)),

                new Tweak("start-ads",
                    "Реклама и «рекомендации» в Пуске",
                    "Убирает предлагаемые приложения, рекламу в Пуске и тихую автоустановку «рекомендованных» игр и программ.",
                    true,
                    RegAction.Dword(CDM, "SystemPaneSuggestionsEnabled", 0),
                    RegAction.Dword(CDM, "SubscribedContent-338388Enabled", 0),
                    RegAction.Dword(CDM, "SilentInstalledAppsEnabled", 0),
                    RegAction.Dword(CDM, "PreInstalledAppsEnabled", 0),
                    RegAction.Dword(CDM, "OemPreInstalledAppsEnabled", 0),
                    RegAction.Dword(ExplorerAdv, "Start_IrisRecommendations", 0),
                    RegAction.Dword(ExplorerAdv, "Start_AccountNotifications", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1)),

                new Tweak("settings-suggestions",
                    "Подсказки в Параметрах и после обновлений",
                    "Без «Давайте завершим настройку устройства», экрана приветствия после обновлений, «советов и рекомендаций» в уведомлениях и предложений в приложении «Параметры».",
                    true,
                    RegAction.Dword(CDM, "SubscribedContent-338389Enabled", 0),
                    RegAction.Dword(CDM, "SubscribedContent-338393Enabled", 0),
                    RegAction.Dword(CDM, "SubscribedContent-353694Enabled", 0),
                    RegAction.Dword(CDM, "SubscribedContent-353696Enabled", 0),
                    RegAction.Dword(CDM, "SubscribedContent-310093Enabled", 0),
                    RegAction.Dword(CDM, "SoftLandingEnabled", 0),
                    RegAction.Dword(@"HKCU\Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "AllowOnlineTips", 0)),

                new Tweak("lockscreen-tips",
                    "Советы и «факты» на экране блокировки",
                    "Сама картинка экрана блокировки остаётся, пропадают только рекламные подписи и советы поверх неё.",
                    true,
                    RegAction.Dword(CDM, "RotatingLockScreenOverlayEnabled", 0),
                    RegAction.Dword(CDM, "SubscribedContent-338387Enabled", 0)),

                new Tweak("explorer-ads",
                    "Реклама в проводнике",
                    "Убирает уведомления поставщиков синхронизации (реклама OneDrive и Microsoft 365) в проводнике.",
                    true,
                    RegAction.Dword(ExplorerAdv, "ShowSyncProviderNotifications", 0)),

                new Tweak("start-web-search",
                    "Bing и веб-результаты в поиске Пуска",
                    "Поиск в Пуске ищет только на компьютере: без результатов Bing, «популярного сейчас», подсказок из интернета и «Главного в поиске» (картинки и подборки дня).",
                    true,
                    RegAction.Dword(@"HKCU\Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1),
                    RegAction.Dword(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0),
                    RegAction.Dword(@"HKCU\Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Search", "EnableDynamicContentInWSB", 0)),

                new Tweak("widgets-feed",
                    "Новости и виджеты на панели задач",
                    "Убирает ленту новостей MSN с рекламой: «Виджеты» в Windows 11 и «Новости и интересы» в Windows 10. Выключено по умолчанию: вместе с лентой пропадает и погода.",
                    false,
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Feeds", "EnableFeeds", 0)),

                new Tweak("copilot",
                    "Copilot в Windows",
                    "Прячет кнопку Copilot и отключает его политикой. Отдельно установленное приложение Copilot не удаляется. Выключено по умолчанию: кто-то им пользуется.",
                    false,
                    RegAction.Dword(@"HKCU\Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
                    RegAction.Dword(ExplorerAdv, "ShowCopilotButton", 0)),

                new Tweak("recall",
                    "Recall и Click to Do — ИИ поверх экрана",
                    "Запрещает Recall сохранять снимки экрана и отключает Click to Do, который разбирает содержимое экрана. Работает только на Copilot+ PC; на остальных компьютерах ничего не меняет.",
                    true,
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
                    RegAction.Dword(@"HKCU\Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo", 1),
                    RegAction.Dword(@"HKCU\Software\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo", 1)),

                new Tweak("activity-history",
                    "История действий",
                    "Windows не собирает и не отправляет историю открытых приложений, файлов и сайтов.",
                    true,
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0),
                    RegAction.Dword(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0)),

                new Tweak("feedback",
                    "Запросы отзывов",
                    "Windows перестаёт спрашивать «Насколько вероятно, что вы порекомендуете…».",
                    true,
                    RegAction.Dword(@"HKCU\Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0),
                    RegAction.Dword(DataCollectionPolicy, "DoNotShowFeedbackNotifications", 1)),

                new Tweak("inking-typing",
                    "Сбор данных рукописного и клавиатурного ввода",
                    "Не отправлять в Microsoft то, что вы печатаете и пишете от руки, для «улучшения распознавания».",
                    true,
                    RegAction.Dword(@"HKCU\Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1),
                    RegAction.Dword(@"HKCU\Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1),
                    RegAction.Dword(@"HKCU\Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0),
                    RegAction.Dword(@"HKCU\Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0),
                    RegAction.Dword(@"HKCU\Software\Microsoft\Input\TIPC", "Enabled", 0)),

                new Tweak("online-speech",
                    "Онлайн-распознавание речи",
                    "Голос не отправляется в Microsoft для распознавания. Выключено по умолчанию: без него не работает голосовой ввод Win+H и диктовка в приложениях.",
                    false,
                    RegAction.Dword(@"HKCU\Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0)),

                new Tweak("error-reporting",
                    "Отправка отчётов об ошибках",
                    "Не отправлять отчёты о сбоях программ в Microsoft. Выключено по умолчанию: иногда эти отчёты помогают Microsoft чинить баги.",
                    false,
                    RegAction.Dword(@"HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1)),
            };
        }
    }
}

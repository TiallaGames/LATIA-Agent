
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LLATIA.Core.Events;

namespace LLATIA.Core.Localization
{
    public sealed class LocalizationService : ILocalizationService
    {
        private readonly IDomainEventBus? _bus;
        private readonly object _gate = new();
        private readonly HashSet<string> _missing = new(StringComparer.Ordinal);
        private IReadOnlyDictionary<string, string> _active;
        private LocalizationCulture _culture;

        public LocalizationService(string? initialCultureCode = null, LocalizationFallbackPolicy? fallback = null, IDomainEventBus? bus = null)
        {
            Fallback = fallback ?? new LocalizationFallbackPolicy();
            _bus = bus;
            _culture = LocalizationCulture.Resolve(initialCultureCode);
            _active = TableFor(_culture);
        }

        public LocalizationCulture CurrentCulture => _culture;
        public LocalizationFallbackPolicy Fallback { get; }
        public int MissingKeyCount { get { lock (_gate) return _missing.Count; } }

        public event Action<LocalizationChangeEvent>? CultureChanged;

        public string this[string key] => Get(new LocalizationKey(key));

        public string Get(LocalizationKey key, string? englishDefault = null)
        {
            try
            {
                if (string.IsNullOrEmpty(key.Value)) return englishDefault ?? "";

                if (_active.TryGetValue(key.Value, out var value)) return value;

                if (Fallback.FallBackToEnglish && !ReferenceEquals(_active, English)
                    && English.TryGetValue(key.Value, out var english)) return english;

                RecordMissing(key.Value);
                if (englishDefault is not null) return englishDefault;
                return Fallback.ShowBracketedKeyWhenMissing ? $"[{key.Value}]" : key.Value;
            }
            catch { return englishDefault ?? key.Value; }
        }

        public string Format(LocalizationKey key, params object?[] arguments)
        {
            var template = Get(key);
            try
            {
                var culture = CultureInfo.GetCultureInfo(_culture.FormattingCulture);
                return string.Format(culture, template, arguments ?? Array.Empty<object?>());
            }
            catch
            {
                return template;
            }
        }

        public void SetCulture(string? code)
        {
            try
            {
                var next = LocalizationCulture.Resolve(code);
                LocalizationCulture previous;
                lock (_gate)
                {
                    if (next.Code == _culture.Code) return;
                    previous = _culture;
                    _culture = next;
                    _active = TableFor(next);
                }
                try { _bus?.Publish(new LanguageChanged(previous.Code, next.Code) { Source = "Localization" }); } catch { }
                try { CultureChanged?.Invoke(new LocalizationChangeEvent(previous, next)); } catch { }
            }
            catch {                                                            }
        }

        private void RecordMissing(string key)
        {
            int total;
            lock (_gate)
            {
                if (_missing.Count >= Fallback.MaxTrackedMissingKeys || !_missing.Add(key)) return;
                total = _missing.Count;
            }
            try { _bus?.Publish(new LocalizationResourceMissing(key, _culture.Code, total) { Source = "Localization" }); } catch { }
        }

        private static IReadOnlyDictionary<string, string> TableFor(LocalizationCulture culture) =>
            culture.Code switch
            {
                "zh-CN" => SimplifiedChinese,
                "zh-TW" => TraditionalChinese,
                "ja" => Japanese,
                "qps-ploc" or "qps-plocm" => Pseudo,
                _ => English,
            };

        private static IReadOnlyDictionary<string, string> Complete(
            IReadOnlyDictionary<string, string> translated)
        {
            var result = new Dictionary<string, string>(English, StringComparer.Ordinal);
            foreach (var pair in translated) result[pair.Key] = pair.Value;
            return result;
        }

        private static IReadOnlyDictionary<string, string> Merge(
            IReadOnlyDictionary<string, string> baseline,
            IReadOnlyDictionary<string, string> additions)
        {
            var result = new Dictionary<string, string>(baseline, StringComparer.Ordinal);
            foreach (var pair in additions) result[pair.Key] = pair.Value;
            return result;
        }

        private static IReadOnlyDictionary<string, string> BuildPseudo()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in English)
                result[pair.Key] = PseudoExpand(pair.Value);
            return result;
        }

        private static string PseudoExpand(string value)
        {
            if (string.IsNullOrEmpty(value) || value == "LLATIA") return value;
            var output = new StringBuilder(value.Length * 2).Append('［').Append('!').Append(' ');
            var placeholderDepth = 0;
            var letters = 0;
            foreach (var character in value)
            {
                if (character == '{') placeholderDepth++;
                if (placeholderDepth > 0)
                {
                    output.Append(character);
                    if (character == '}') placeholderDepth--;
                    continue;
                }

                output.Append(character switch
                {
                    'a' => 'à', 'A' => 'À', 'e' => 'ë', 'E' => 'Ë', 'i' => 'ï', 'I' => 'Ï',
                    'o' => 'ô', 'O' => 'Ô', 'u' => 'ü', 'U' => 'Ü', 'y' => 'ÿ', 'Y' => 'Ÿ',
                    _ => character,
                });
                if (char.IsLetter(character)) letters++;
            }
            output.Append(' ');
            output.Append('~', Math.Max(2, letters / 3));
            return output.Append(' ').Append('!').Append('］').ToString();
        }


        private static readonly IReadOnlyDictionary<string, string> EnglishBase = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["common.app-title"] = "LLATIA",
            ["common.ok"] = "OK",
            ["common.cancel"] = "Cancel",
            ["common.close"] = "Close",
            ["common.save"] = "Save",
            ["common.refresh"] = "Refresh",
            ["common.clear"] = "Clear",
            ["common.confirm-again"] = "press again to confirm",
            ["common.loading"] = "loading…",
            ["common.on"] = "On",
            ["common.off"] = "Off",

            ["nav.media"] = "Media",
            ["nav.memory"] = "Memory Palace",
            ["nav.persona"] = "Persona Lab",
            ["nav.observability"] = "Observability",
            ["nav.settings"] = "Settings",
            ["nav.sidebar-toggle"] = "Collapse or expand the sidebar",

            ["settings.language-card"] = "Language & Accessibility",
            ["settings.language-hint"] = "Choose the app language and accessibility preferences. Technical identifiers, model ids, and paths stay in their original form.",
            ["settings.language-label"] = "Language",
            ["settings.language-auto"] = "Auto (match system)",
            ["settings.reduced-motion"] = "Reduce motion",
            ["settings.reduced-motion-hint"] = "Minimize non-essential animations and transitions.",
            ["settings.language-restart-note"] = "Navigation and Simple Mode apply immediately; some open pages refresh their text the next time they load.",
            ["settings.missing-keys"] = "missing localization keys this session",

            ["persona.title"] = "Persona Lab",
            ["memory.title"] = "Memory Palace",
            ["memory.load-more"] = "Load more",
            ["agent.tasks"] = "Agent Tasks",
            ["permissions.approve"] = "Approve",
            ["permissions.deny"] = "Deny",
            ["permissions.review-needed"] = "needs your approval",
            ["providers.title"] = "AI Providers",
            ["connectors.title"] = "Agent Connectors",
            ["voice.title"] = "Voice & Speech",
            ["auth.signed-in"] = "Signed in",
            ["auth.needs-sign-in"] = "Needs sign-in",
            ["auth.connection-issue"] = "Connection issue",
            ["validation.checks-passed"] = "Checks passed.",
            ["validation.needs-attention"] = "Needs attention",
            ["health.healthy"] = "Everything looks good.",
            ["errors.generic"] = "Something went wrong — the app keeps running.",

            ["a11y.status-ok"] = "OK",
            ["a11y.status-warning"] = "Warning",
            ["a11y.status-error"] = "Error",
        };

        private static readonly IReadOnlyDictionary<string, string> English =
            Merge(EnglishBase, DesktopLocalizationResources.English);

        private static readonly IReadOnlyDictionary<string, string> SimplifiedChinese = Complete(Merge(
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["common.app-title"] = "LLATIA",
            ["common.ok"] = "确定",
            ["common.cancel"] = "取消",
            ["common.close"] = "关闭",
            ["common.save"] = "保存",
            ["common.refresh"] = "刷新",
            ["common.clear"] = "清除",
            ["common.confirm-again"] = "再按一次确认",
            ["common.loading"] = "加载中…",
            ["common.on"] = "开",
            ["common.off"] = "关",

            ["nav.media"] = "媒体",
            ["nav.memory"] = "记忆宫殿",
            ["nav.persona"] = "人格实验室",
            ["nav.observability"] = "可观测性",
            ["nav.settings"] = "设置",
            ["nav.sidebar-toggle"] = "折叠或展开侧边栏",

            ["settings.language-card"] = "语言与无障碍",
            ["settings.language-hint"] = "选择应用语言与无障碍偏好。技术标识符、模型 id 与路径保持原文。",
            ["settings.language-label"] = "语言",
            ["settings.language-auto"] = "自动（跟随系统）",
            ["settings.reduced-motion"] = "减少动效",
            ["settings.reduced-motion-hint"] = "尽量减少非必要的动画与过渡。",
            ["settings.language-restart-note"] = "导航与简洁模式立即生效；部分已打开页面在下次加载时更新文本。",
            ["settings.missing-keys"] = "本会话缺失的本地化键",

            ["persona.title"] = "人格实验室",
            ["memory.title"] = "记忆宫殿",
            ["memory.load-more"] = "加载更多",
            ["agent.tasks"] = "代理任务",
            ["permissions.approve"] = "批准",
            ["permissions.deny"] = "拒绝",
            ["permissions.review-needed"] = "需要你的批准",
            ["providers.title"] = "AI 提供方",
            ["connectors.title"] = "代理连接器",
            ["voice.title"] = "语音",
            ["auth.signed-in"] = "已登录",
            ["auth.needs-sign-in"] = "需要登录",
            ["auth.connection-issue"] = "连接异常",
            ["validation.checks-passed"] = "检查通过。",
            ["validation.needs-attention"] = "需要关注",
            ["health.healthy"] = "一切正常。",
            ["errors.generic"] = "出了点问题 — 应用仍在运行。",

            ["a11y.status-ok"] = "正常",
            ["a11y.status-warning"] = "警告",
            ["a11y.status-error"] = "错误",
        }, DesktopLocalizationResources.SimplifiedChinese));

        private static readonly IReadOnlyDictionary<string, string> TraditionalChinese = Complete(Merge(
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["common.app-title"] = "LLATIA",
            ["common.ok"] = "確定",
            ["common.cancel"] = "取消",
            ["common.close"] = "關閉",
            ["common.save"] = "儲存",
            ["common.refresh"] = "重新整理",
            ["common.clear"] = "清除",
            ["common.confirm-again"] = "再按一次確認",
            ["common.loading"] = "載入中…",
            ["common.on"] = "開",
            ["common.off"] = "關",
            ["nav.media"] = "媒體",
            ["nav.memory"] = "記憶宮殿",
            ["nav.persona"] = "人格實驗室",
            ["nav.observability"] = "可觀測性",
            ["nav.settings"] = "設定",
            ["nav.sidebar-toggle"] = "收合或展開側邊欄",
            ["settings.language-card"] = "語言與無障礙",
            ["settings.language-hint"] = "選擇應用程式語言與無障礙偏好。技術識別碼、模型 id 與路徑維持原文。",
            ["settings.language-label"] = "語言",
            ["settings.language-auto"] = "自動（跟隨系統）",
            ["settings.reduced-motion"] = "減少動態效果",
            ["settings.reduced-motion-hint"] = "盡量減少非必要的動畫與轉場。",
            ["settings.language-restart-note"] = "導覽與簡潔模式立即生效；部分已開啟頁面會在下次載入時更新文字。",
            ["settings.missing-keys"] = "本次工作階段缺少的本地化鍵",
            ["persona.title"] = "人格實驗室",
            ["memory.title"] = "記憶宮殿",
            ["memory.load-more"] = "載入更多",
            ["agent.tasks"] = "代理工作",
            ["permissions.approve"] = "允許",
            ["permissions.deny"] = "拒絕",
            ["permissions.review-needed"] = "需要你的允許",
            ["providers.title"] = "AI 提供者",
            ["connectors.title"] = "代理連接器",
            ["voice.title"] = "語音",
            ["auth.signed-in"] = "已登入",
            ["auth.needs-sign-in"] = "需要登入",
            ["auth.connection-issue"] = "連線異常",
            ["validation.checks-passed"] = "檢查通過。",
            ["validation.needs-attention"] = "需要注意",
            ["health.healthy"] = "一切正常。",
            ["errors.generic"] = "發生問題，但應用程式仍在執行。",
            ["a11y.status-ok"] = "正常",
            ["a11y.status-warning"] = "警告",
            ["a11y.status-error"] = "錯誤",
        }, DesktopLocalizationResources.TraditionalChinese));

        private static readonly IReadOnlyDictionary<string, string> Japanese = Complete(Merge(
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["common.app-title"] = "LLATIA",
            ["common.ok"] = "OK",
            ["common.cancel"] = "キャンセル",
            ["common.close"] = "閉じる",
            ["common.save"] = "保存",
            ["common.refresh"] = "更新",
            ["common.clear"] = "クリア",
            ["common.confirm-again"] = "もう一度押して確認",
            ["common.loading"] = "読み込み中…",
            ["common.on"] = "オン",
            ["common.off"] = "オフ",
            ["nav.media"] = "メディア",
            ["nav.memory"] = "メモリーパレス",
            ["nav.persona"] = "ペルソナラボ",
            ["nav.observability"] = "可観測性",
            ["nav.settings"] = "設定",
            ["nav.sidebar-toggle"] = "サイドバーを折りたたむ／展開する",
            ["settings.language-card"] = "言語とアクセシビリティ",
            ["settings.language-hint"] = "アプリの言語とアクセシビリティ設定を選択します。技術 ID、モデル ID、パスは原文のままです。",
            ["settings.language-label"] = "言語",
            ["settings.language-auto"] = "自動（システムに合わせる）",
            ["settings.reduced-motion"] = "視覚効果を減らす",
            ["settings.reduced-motion-hint"] = "不要なアニメーションと切り替え効果を抑えます。",
            ["settings.language-restart-note"] = "ナビゲーションと簡易モードはすぐに反映されます。一部のページは次回表示時に更新されます。",
            ["settings.missing-keys"] = "このセッションで不足している翻訳キー",
            ["persona.title"] = "ペルソナラボ",
            ["memory.title"] = "メモリーパレス",
            ["memory.load-more"] = "さらに読み込む",
            ["agent.tasks"] = "エージェントタスク",
            ["permissions.approve"] = "許可",
            ["permissions.deny"] = "拒否",
            ["permissions.review-needed"] = "許可が必要です",
            ["providers.title"] = "AI プロバイダー",
            ["connectors.title"] = "エージェントコネクター",
            ["voice.title"] = "音声",
            ["auth.signed-in"] = "サインイン済み",
            ["auth.needs-sign-in"] = "サインインが必要です",
            ["auth.connection-issue"] = "接続に問題があります",
            ["validation.checks-passed"] = "チェックに合格しました。",
            ["validation.needs-attention"] = "確認が必要です",
            ["health.healthy"] = "すべて正常です。",
            ["errors.generic"] = "問題が発生しましたが、アプリは動作を続けます。",
            ["a11y.status-ok"] = "正常",
            ["a11y.status-warning"] = "警告",
            ["a11y.status-error"] = "エラー",
        }, DesktopLocalizationResources.Japanese));

        private static readonly IReadOnlyDictionary<string, string> Pseudo = BuildPseudo();
    }
}

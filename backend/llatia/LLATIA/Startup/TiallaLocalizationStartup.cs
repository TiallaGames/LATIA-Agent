using System;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Localization;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaLocalizationStartup
    {
        public static IServiceCollection AddTiallaLocalization(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<ILocalizationService>(sp =>
            {
                var service = new LocalizationService(
                    initialCultureCode: settings.UiLanguage,
                    bus: sp.GetService<IDomainEventBus>());

                ApplyCultureFormatting(settings.UiLanguage);

                var lastLanguage = settings.UiLanguage;
                var lastMotion = settings.ReducedMotion;
                var bus = sp.GetService<IDomainEventBus>();
                settings.Changed += () =>
                {
                    try
                    {
                        if (!string.Equals(lastLanguage, settings.UiLanguage, StringComparison.OrdinalIgnoreCase))
                        {
                            lastLanguage = settings.UiLanguage;
                            service.SetCulture(settings.UiLanguage);
                            ApplyCultureFormatting(settings.UiLanguage);
                        }
                        if (lastMotion != settings.ReducedMotion)
                        {
                            lastMotion = settings.ReducedMotion;
                            try
                            {
                                bus?.Publish(new AccessibilityPreferenceChanged(
                                    "ReducedMotion", settings.ReducedMotion ? "on" : "off")
                                { Source = "Localization" });
                            }
                            catch { }
                        }
                    }
                    catch {                                                           }
                };
                return service;
            });
            services.AddSingleton<ILocalizationFormatter, LocalizationFormatter>();
            return services;
        }

        private static void ApplyCultureFormatting(string? code)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(code) || code.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                    return;
                var resolved = LocalizationCulture.Resolve(code);
                var culture = new System.Globalization.CultureInfo(resolved.FormattingCulture);
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
                System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
            }
            catch {                                                }
        }
    }
}

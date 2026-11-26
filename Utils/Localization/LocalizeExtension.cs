#if VPET_AVALONIA
using Avalonia.Data;
using Avalonia.Markup.Xaml;
#else
using System.Windows.Data;
using System.Windows.Markup;
#endif

namespace VPetLLM.Utils.Localization
{
#if !VPET_AVALONIA
    [MarkupExtensionReturnType(typeof(string))]
#endif
    public class LocalizeExtension : MarkupExtension
    {
        public string KeyPath { get; set; }
        public string LangCode { get; set; } = "zh-hans";
        public string Prefix { get; set; }
        public string Suffix { get; set; }
        public string Default { get; set; }

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            if (string.IsNullOrWhiteSpace(KeyPath))
                return Default ?? $"[{KeyPath}]";

#if VPET_AVALONIA
            var binding = new ReflectionBinding($"[{KeyPath}]")
#else
            var binding = new Binding($"[{KeyPath}]")
#endif
            {
                Source = LocalizationService.Instance,
                Mode = BindingMode.OneWay,
#if !VPET_AVALONIA
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                IsAsync = false,
#endif
                TargetNullValue = Default ?? $"[{KeyPath}]",
                FallbackValue = Default ?? $"[{KeyPath}]",
            };

            var prefix = Prefix ?? string.Empty;
            var suffix = Suffix ?? string.Empty;
            if (!string.IsNullOrEmpty(prefix) || !string.IsNullOrEmpty(suffix))
            {
                binding.StringFormat = $"{prefix}{{0}}{suffix}";
            }

#if VPET_AVALONIA
            return binding;
#else
            return binding.ProvideValue(serviceProvider);
#endif
        }
    }
}
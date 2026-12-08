using RandomizerCommon.Localization;
using ReactiveUI.SourceGenerators;
using System;
using System.Reactive;
using static RandomizerCommon.Messages;

namespace RandomizerCommon.ViewModels
{
    public partial class KeyItemStatsViewModel : ViewModelBase
    {
        [Reactive] private int? _tests = 1000;
        [Reactive] private bool _rerollSeed = true;

        public IObservable<string> Title { get; } = AvaloniaMessages.FromText(titleText);

        [Localize]
        private static readonly Text titleText = new Text(
            "Run key item stats",
            "KeyItemStatsForm_title");

        [ReactiveCommand]
        public Unit Run()
        {
            return Unit.Default;
        }
    }
}

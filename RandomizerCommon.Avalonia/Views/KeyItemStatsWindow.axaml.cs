using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.ReactiveUI;
using RandomizerCommon.ViewModels;
using ReactiveUI;
using System;

namespace RandomizerCommon.Views;

public partial class KeyItemStatsWindow : ReactiveWindow<KeyItemStatsViewModel>
{
    public KeyItemStatsWindow()
    {
        InitializeComponent();

        if (Design.IsDesignMode) return;

        this.WhenActivated(action => action(ViewModel!.RunCommand.Subscribe(u => Close(u))));
    }
}
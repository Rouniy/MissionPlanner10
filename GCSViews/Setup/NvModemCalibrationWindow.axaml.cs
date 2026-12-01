using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using MissionPlanner.Services;
using MissionPlanner.ViewModels.Setup;

namespace MissionPlanner.Views.Setup;

/// <summary>
/// The calibration bank of one modem: read, exported, imported or cleared whole. Saving restarts
/// the modem with its radios stopped, so no button is the default one, each save is confirmed, and
/// the window stays open until a committed save's outcome is known.
/// </summary>
public partial class NvModemCalibrationWindow : Window {
  private static readonly FilePickerFileType BankFile = new("Calibration bank") {
    Patterns = ["*.json"],
  };

  private static readonly FilePickerFileType AnyBank = new("Calibration bank or record") {
    Patterns = ["*.json", "*.bin"],
  };

  private NvModemCalibrationViewModel? _calibration;

  public NvModemCalibrationWindow() {
    AvaloniaXamlLoader.Load(this);
    this.FindControl<Button>("CalibrationRead")!.Click += (_, _) => ViewModel?.ReadBank();
    this.FindControl<Button>("CalibrationExport")!.Click += Export;
    this.FindControl<Button>("CalibrationImport")!.Click += Import;
    this.FindControl<Button>("CalibrationClear")!.Click += Clear;
    this.FindControl<Button>("CalibrationClose")!.Click += (_, _) => Close();
    Closing += (_, args) => {
      if (ViewModel is { } calibration && !calibration.TryClose()) {
        args.Cancel = true;
      }
    };
    DataContextChanged += (_, _) => Follow(ViewModel);
    Closed += (_, _) => Follow(null);
  }

  private NvModemCalibrationViewModel? ViewModel => DataContext as NvModemCalibrationViewModel;

  private void Follow(NvModemCalibrationViewModel? calibration) {
    if (_calibration != null) {
      _calibration.CloseRequested -= Close;
    }
    _calibration = calibration;
    if (_calibration != null) {
      _calibration.CloseRequested += Close;
      _calibration.Confirm = question => Dialogs.Confirm(Title ?? "Ranging calibration", question);
    }
  }

  private async void Export(object? sender, RoutedEventArgs e) {
    if (ViewModel is not { } calibration) {
      return;
    }
    IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
      Title = "Export calibration bank",
      DefaultExtension = "json",
      SuggestedFileName = "calibration-bank.json",
      FileTypeChoices = [BankFile],
    });
    if (file?.TryGetLocalPath() is { } path) {
      calibration.ExportBank(path);
    }
  }

  private async void Import(object? sender, RoutedEventArgs e) {
    if (ViewModel is not { } calibration) {
      return;
    }
    IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
        new FilePickerOpenOptions {
          Title = "Import calibration bank",
          AllowMultiple = false,
          FileTypeFilter = [AnyBank, FilePickerFileTypes.All],
        });
    if (files.Count != 0 && files[0].TryGetLocalPath() is { } path) {
      await calibration.ImportBank(path);
    }
  }

  private async void Clear(object? sender, RoutedEventArgs e) {
    if (ViewModel is { } calibration) {
      await calibration.ClearBank();
    }
  }
}

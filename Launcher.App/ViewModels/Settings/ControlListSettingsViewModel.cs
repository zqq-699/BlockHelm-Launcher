/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Controls;
using Launcher.App.Resources;

namespace Launcher.App.ViewModels.Settings;

public sealed partial class ControlListSettingsViewModel : SettingsSectionViewModelBase
{
    internal ControlListSettingsViewModel(SettingsPersistenceCoordinator persistence)
        : base(persistence)
    {
        foreach (var control in SettingsInteractiveControlCatalog.Create())
            InteractiveControls.Add(control);
        selectedControlDemoComboOption = InteractiveControls.FirstOrDefault();
        selectedInteractiveControl = InteractiveControls.FirstOrDefault();
        ControlDemoFileTree = CreateSampleFileTree();
    }

    public ObservableCollection<SettingsInteractiveControlItem> InteractiveControls { get; } = [];

    public FileTreeState ControlDemoFileTree { get; }

    [ObservableProperty] private string controlDemoInputText = Strings.Settings_ControlDemoDefaultInput;
    [ObservableProperty] private string controlDemoMultilineText = Strings.Settings_ControlDemoDefaultMultilineInput;
    [ObservableProperty] private string controlDemoSearchText = string.Empty;
    [ObservableProperty] private string controlDemoStatusText = Strings.Settings_ControlDemoStatusReady;
    [ObservableProperty] private bool controlDemoSwitchEnabled = true;
    [ObservableProperty] private bool? controlDemoTickBoxChecked = true;
    [ObservableProperty] private bool? controlDemoTickBoxIndeterminate;
    [ObservableProperty] private bool? controlDemoTickBoxUnchecked = false;
    [ObservableProperty] private double controlDemoSliderValue = 48;
    [ObservableProperty] private bool controlDemoSecondaryMenuSelected = true;
    [ObservableProperty] private int controlDemoProgress = 64;
    [ObservableProperty] private SettingsInteractiveControlItem? selectedControlDemoComboOption;
    [ObservableProperty] private SettingsInteractiveControlItem? selectedInteractiveControl;

    [RelayCommand]
    private void RunControlDemoAction()
    {
        ControlDemoProgress = ControlDemoProgress >= 100 ? 20 : ControlDemoProgress + 20;
        ControlDemoStatusText = Strings.Settings_ControlDemoStatusClicked;
        ControlDemoSecondaryMenuSelected = !ControlDemoSecondaryMenuSelected;
    }

    private static FileTreeState CreateSampleFileTree()
    {
        var bhl = new FileTreeNode("BHL", "BHL", isDirectory: true);
        bhl.AddChild(new FileTreeNode("instance.json", "BHL/instance.json", isDirectory: false, isChecked: true));
        bhl.AddChild(new FileTreeNode("manifest.json", "BHL/manifest.json", isDirectory: false, isChecked: true));

        var blueprints = new FileTreeNode("blueprints", "blueprints", isDirectory: true, isExpanded: true);
        var zhoo47 = blueprints.AddChild(new FileTreeNode("zhoo47", "blueprints/zhoo47", isDirectory: true));
        zhoo47.AddChild(new FileTreeNode("castle.nbt", "blueprints/zhoo47/castle.nbt", isDirectory: false, isChecked: false));
        zhoo47.AddChild(new FileTreeNode("factory.nbt", "blueprints/zhoo47/factory.nbt", isDirectory: false, isChecked: false));

        var config = new FileTreeNode(
            "config",
            "config",
            isDirectory: true,
            description: Strings.Settings_ControlDemoFileTreeConfigDescription,
            isExpanded: true);
        var advancedPeripherals = config.AddChild(new FileTreeNode(
            "advancedperipherals",
            "config/advancedperipherals",
            isDirectory: true,
            isExpanded: true));
        advancedPeripherals.AddChild(new FileTreeNode("general.toml", "config/advancedperipherals/general.toml", isDirectory: false, isChecked: true));
        advancedPeripherals.AddChild(new FileTreeNode("world-1.toml.bak", "config/advancedperipherals/world-1.toml.bak", isDirectory: false, isChecked: true));
        advancedPeripherals.AddChild(new FileTreeNode("world.toml", "config/advancedperipherals/world.toml", isDirectory: false, isChecked: true));

        var aether = config.AddChild(new FileTreeNode("aether", "config/aether", isDirectory: true));
        aether.AddChild(new FileTreeNode("aether-client.toml", "config/aether/aether-client.toml", isDirectory: false, isChecked: true));
        aether.AddChild(new FileTreeNode("aether-common.toml", "config/aether/aether-common.toml", isDirectory: false, isChecked: true));

        var almostUnified = config.AddChild(new FileTreeNode("almostunified", "config/almostunified", isDirectory: true));
        almostUnified.AddChild(new FileTreeNode("unify.json", "config/almostunified/unify.json", isDirectory: false, isChecked: false));

        var apotheosis = config.AddChild(new FileTreeNode("apotheosis", "config/apotheosis", isDirectory: true));
        apotheosis.AddChild(new FileTreeNode("adventure.cfg", "config/apotheosis/adventure.cfg", isDirectory: false, isChecked: true));
        apotheosis.AddChild(new FileTreeNode("enchanting.cfg", "config/apotheosis/enchanting.cfg", isDirectory: false, isChecked: true));

        var kubejs = new FileTreeNode(
            "kubejs",
            "kubejs",
            isDirectory: true,
            description: Strings.Settings_ControlDemoFileTreeScriptsDescription);
        var clientScripts = kubejs.AddChild(new FileTreeNode("client_scripts", "kubejs/client_scripts", isDirectory: true));
        clientScripts.AddChild(new FileTreeNode("jei_hide.js", "kubejs/client_scripts/jei_hide.js", isDirectory: false, isChecked: true));
        var serverScripts = kubejs.AddChild(new FileTreeNode("server_scripts", "kubejs/server_scripts", isDirectory: true));
        serverScripts.AddChild(new FileTreeNode("recipes.js", "kubejs/server_scripts/recipes.js", isDirectory: false, isChecked: true));

        var options = new FileTreeNode(
            "options.txt",
            "options.txt",
            isDirectory: false,
            description: Strings.Settings_ControlDemoFileTreeOptionsDescription,
            isChecked: false);

        return new FileTreeState([bhl, blueprints, config, kubejs, options]);
    }
}

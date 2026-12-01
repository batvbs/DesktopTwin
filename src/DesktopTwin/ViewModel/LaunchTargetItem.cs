using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DesktopTwin.Localization;
using DesktopTwin.Models;

namespace DesktopTwin.ViewModel;

/// <summary>
/// 「在分身内启动」列表里的一条目标程序，供菜单和启动管理界面绑定。
/// </summary>
public sealed partial class LaunchTargetItem : ObservableObject
{
    private readonly LaunchTarget _model;
    private readonly Action _changed;

    public LaunchTargetItem(LaunchTarget model, Action changed)
    {
        _model = model;
        _changed = changed;
        _editPath = model.Path;
        _editArguments = model.Arguments;
    }

    /// <summary>底层设置对象。</summary>
    public LaunchTarget Model => _model;

    public string Path => _model.Path;

    /// <summary>只显示文件名；完整路径在编辑态里显示。</summary>
    public string FileName => System.IO.Path.GetFileName(_model.Path);

    /// <summary>菜单项文字：管理员启动时带前缀。</summary>
    public string MenuHeader => _model.RunAsAdministrator
        ? Locale.Format("Menu.LaunchItem.AdminFormat", FileName)
        : FileName;

    public string Arguments
    {
        get => _model.Arguments;
        set
        {
            if (string.Equals(_model.Arguments, value, StringComparison.Ordinal))
            {
                return;
            }

            _model.Arguments = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public bool RunAsAdministrator
    {
        get => _model.RunAsAdministrator;
        set
        {
            if (_model.RunAsAdministrator == value)
            {
                return;
            }

            _model.RunAsAdministrator = value;
            if (!value)
            {
                // 关掉提权就不需要授权了，避免以后误用。
                _model.ElevatedLaunchConsent = null;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(MenuHeader));
            _changed();
        }
    }

    public bool LaunchOnConnect
    {
        get => _model.LaunchOnConnect;
        set
        {
            if (_model.LaunchOnConnect == value)
            {
                return;
            }

            _model.LaunchOnConnect = value;
            OnPropertyChanged();
            _changed();
        }
    }

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editPath;

    [ObservableProperty]
    private string _editArguments;

    /// <summary>进入原位编辑：显示完整路径和参数。</summary>
    public void BeginEdit()
    {
        EditPath = _model.Path;
        EditArguments = _model.Arguments;
        IsEditing = true;
    }

    public void CancelEdit() => IsEditing = false;

    /// <summary>
    /// 提交原位编辑。路径必须是已存在的绝对路径。
    /// </summary>
    public bool TryCommitEdit(out string error)
    {
        var path = EditPath.Trim();
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
        {
            error = Locale.Get("LaunchManager.InvalidPath");
            return false;
        }

        if (!File.Exists(path))
        {
            error = Locale.Get("LaunchManager.FileNotFound");
            return false;
        }

        var changed = !string.Equals(_model.Path, path, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(_model.Arguments, EditArguments, StringComparison.Ordinal);

        _model.Path = System.IO.Path.GetFullPath(path);
        _model.Arguments = EditArguments;
        if (changed)
        {
            // 路径/参数变了，原来的提权授权随之失效。
            _model.ElevatedLaunchConsent = null;
        }

        IsEditing = false;
        error = string.Empty;
        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(MenuHeader));
        _changed();
        return true;
    }
}

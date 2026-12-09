using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DesktopTwin.Localization;
using DesktopTwin.Models;
using DesktopTwin.Services;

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
        _editWorkingDirectory = model.WorkingDirectory;
    }

    /// <summary>底层设置对象。</summary>
    public LaunchTarget Model => _model;

    public string Path => _model.Path;
    public string WorkingDirectory => _model.WorkingDirectory;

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

    [ObservableProperty]
    private string _editWorkingDirectory;

    /// <summary>进入原位编辑：显示完整路径和参数。</summary>
    public void BeginEdit()
    {
        EditPath = _model.Path;
        EditArguments = _model.Arguments;
        EditWorkingDirectory = _model.WorkingDirectory;
        IsEditing = true;
    }

    public void CancelEdit() => IsEditing = false;

    /// <summary>
    /// 校验草稿路径：必须是启动器接受的本地 .exe。返回规范化后的完整路径。
    /// </summary>
    public bool TryValidateEdit(out string fullPath, out string error)
    {
        fullPath = string.Empty;
        try
        {
            fullPath = ChildSessionProcessLauncher.ValidateExecutablePath(EditPath.Trim());
            error = string.Empty;
            return true;
        }
        catch (FileNotFoundException)
        {
            error = Locale.Get("LaunchManager.FileNotFound");
            return false;
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            error = Locale.Get("LaunchManager.InvalidExecutable");
            return false;
        }
    }

    /// <summary>
    /// 提交已校验过的路径。路径和参数没变时只退出编辑态。
    /// </summary>
    public bool TryCommitEdit(string fullPath, out string error)
    {
        var directory = EditWorkingDirectory?.Trim() ?? string.Empty;
        if (directory.Length != 0)
        {
            try { directory = ChildSessionProcessLauncher.ValidateWorkingDirectory(directory); }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                return false;
            }
        }

        var changed = !string.Equals(_model.Path, fullPath, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(_model.Arguments, EditArguments, StringComparison.Ordinal)
                      || !string.Equals(_model.WorkingDirectory, directory, StringComparison.OrdinalIgnoreCase);

        _model.Path = fullPath;
        _model.Arguments = EditArguments;
        _model.WorkingDirectory = directory;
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

// ==============================================================================
// CTS ZERO TRUST ENGINE - ENROLLED LOCAL OPERATOR DISPLAY MODEL
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// ==============================================================================

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_LOCAL_PROFILE_MODEL]
// Compiled-binding model for multi-user desktop operator cards
// ==============================================================================
public sealed class LocalProfileModel : INotifyPropertyChanged
{
    private Bitmap? _localAvatar;

    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = "CTS Operator";
    public string EnrolledAtDisplay { get; set; } = string.Empty;

    public Bitmap? LocalAvatar
    {
        get => _localAvatar;
        set
        {
            if (ReferenceEquals(_localAvatar, value))
            {
                return;
            }
            _localAvatar = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasAvatar));
            OnPropertyChanged(nameof(HasNoAvatar));
        }
    }

    public bool HasAvatar => _localAvatar != null;
    public bool HasNoAvatar => _localAvatar == null;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
// ==============================================================================
// [LANDMARK END: SECTION_LOCAL_PROFILE_MODEL]
// ==============================================================================
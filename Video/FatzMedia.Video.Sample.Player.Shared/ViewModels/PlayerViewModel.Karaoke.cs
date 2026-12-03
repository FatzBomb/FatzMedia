using CommunityToolkit.Mvvm.Input;

namespace FatzMedia.Video.Sample.Player.Shared.ViewModels;

/// <summary>One entry of the MPX channel-select list; its text is what the host's drop-down shows.</summary>
public sealed record MpxChoice(AudioMpxMode Mode, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>
/// Balance, MPX channel select and vocal removal in the Audio flyout, applied live through
/// <see cref="PlayerCore.Karaoke"/>. The defaults leave the audio exactly as it is.
/// </summary>
public partial class PlayerViewModel
{
    static readonly MpxChoice[] MpxChoiceList =
    [
        new(AudioMpxMode.Off, "Off (stereo)"),
        new(AudioMpxMode.LeftToBoth, "Left to both"),
        new(AudioMpxMode.RightToBoth, "Right to both"),
    ];

    /// <summary>Gets the MPX modes for a drop-down: normal stereo, the file's left or its right channel on both speakers.</summary>
    public IReadOnlyList<MpxChoice> MpxChoices { get; } = MpxChoiceList;

    /// <summary>Gets the command that puts the balance back to the centre.</summary>
    public RelayCommand CenterBalanceCommand { get; private set; } = null!;

    /// <summary>Gets or sets the stereo balance, -1 (left side only) to 1 (right side only); 0 is the centre.</summary>
    public double Balance
    {
        get;
        set
        {
            if (SetProperty(ref field, double.IsFinite(value) ? Math.Round(Math.Clamp(value, -1.0, 1.0), 2) : 0))
                ApplyKaraoke();
        }
    }

    /// <summary>Gets or sets the MPX mode: which channel of the file is heard, on both speakers.</summary>
    public MpxChoice Mpx
    {
        get;
        set
        {
            if (value is not null && SetProperty(ref field, value))
                ApplyKaraoke();
        }
    } = MpxChoiceList[0];

    /// <summary>Gets or sets the vocal removal strength, 0 (off) to 1.</summary>
    public double VocalRemoval
    {
        get;
        set
        {
            if (SetProperty(ref field, double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0.0, 1.0), 2) : 0))
                ApplyKaraoke();
        }
    }

    /// <summary>Gets or sets the frequency in Hz below which vocal removal leaves the audio alone (the bass).</summary>
    public double VocalBassHz
    {
        get;
        set
        {
            var clamped = Math.Round(Math.Clamp(double.IsFinite(value) ? value : AudioKaraokeSettings.DefaultVocalBassHz, 0, AudioKaraokeSettings.MaximumVocalBassHz));
            if (SetProperty(ref field, clamped))
                ApplyKaraoke();
        }
    } = AudioKaraokeSettings.DefaultVocalBassHz;

    void InitializeKaraokeControls() => CenterBalanceCommand = new RelayCommand(CenterBalance);

    AudioKaraokeSettings BuildKaraokeSettings() => new()
    {
        Balance = Balance,
        Mpx = Mpx.Mode,
        VocalRemoval = VocalRemoval,
        VocalBassHz = VocalBassHz,
    };

    void ApplyKaraoke()
    {
        if (Player is not { } player)
            return;

        player.Karaoke = BuildKaraokeSettings();
    }

    void CenterBalance()
    {
        Balance = 0;
        StatusText = "Balance centred.";
    }
}

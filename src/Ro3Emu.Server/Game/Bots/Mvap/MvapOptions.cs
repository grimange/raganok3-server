using Rap.Mvap;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game.Bots;

internal sealed class MvapOptions
{
    public const long SouthGate = 10111;
    public const long RootTask = 10101010, PlotTask = 10101020;
    public const int RootRegion = 10000001, PlotRegion = 1010102001, Landmark = 100196;
    public const long Plot = 18;

    public bool Enabled { get; set; }
    public string RealmId { get; set; } = "";
    public string Account { get; set; } = "";
    public string RoleName { get; set; } = "";
    public long ObserverRole { get; set; }
    public int Line { get; set; } = 1;
    public bool LandmarkVerified { get; set; }
    public double Progress { get; set; } = 0.8;
    public double Curiosity { get; set; } = 0.5;

    internal Profile Motives => new(Progress, Curiosity);

    internal void Validate()
    {
        if (!OperatingSystem.IsLinux() || !AccountStore.IsMvapAccount(Account) || !Guid.TryParse(RealmId, out _)
            || Account.Length is < 10 or > 32 || Account.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
            || RoleName.Length is < 2 or > 16 || RoleName.Any(c => !char.IsAsciiLetter(c))
            || ObserverRole <= 0 || Line != 1 || !double.IsFinite(Progress) || Progress is < 0 or > 1
            || !double.IsFinite(Curiosity) || Curiosity is < 0 or > 1)
            throw new InvalidOperationException("Invalid Ro3Emu:SoloWorld:AutonomousPlayer configuration.");
    }
}

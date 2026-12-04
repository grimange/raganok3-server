namespace Ro3Emu.Server.Game;

public sealed partial class CharacterService
{
    /// <summary>
    /// Role blob "job_exp_catchup" (JSON): present once the role's debt is decided. Each payment commits it together with
    /// its EXP, so a crash cannot pay a part twice or lose it. A marker without Remaining owes nothing.
    /// </summary>
    public sealed class JobExpCatchUpState
    {
        public long Granted { get; set; }
        public long Remaining { get; set; }

        /// <summary>The job rank paid last: the next payment waits for another rank.</summary>
        public int Rank { get; set; }
    }
}

using System.Collections.Generic;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    internal static unsafe partial class AiTest
    {
        private static Dictionary<string, object> CmdEnemyGroups(Args args) => EnemyGroupSync.Bench();
    }
}

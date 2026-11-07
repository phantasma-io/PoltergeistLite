using System;
using UnityEngine.Assemblies;

namespace Phantasma.Tests
{
    /// <summary>
    /// Finds a type by its full name for the tests. The test assembly cannot reference
    /// Assembly-CSharp, so the tests reach the wallet's types by name.
    /// </summary>
    internal static class LoadedTypes
    {
        /// <summary>
        /// Returns the type with this full name from the assemblies that are loaded now,
        /// or null when none of them has it.
        /// </summary>
        public static Type Find(string fullName)
        {
            // AppDomain.GetAssemblies can also return assemblies that a script reload has unloaded,
            // and a test would then check old code. CurrentAssemblies lists only the loaded ones.
            foreach (var assembly in CurrentAssemblies.GetLoadedAssemblies())
            {
                var type = assembly.GetType(fullName);
                if (type != null)
                {
                    return type;
                }
            }

            return null;
        }
    }
}

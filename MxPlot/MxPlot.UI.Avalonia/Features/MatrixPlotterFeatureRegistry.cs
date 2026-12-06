using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MxPlot.UI.Avalonia.Features
{
    /// <summary>The features offered in the menu of every <see cref="Views.MatrixPlotter"/> window.</summary>
    public static class MatrixPlotterFeatureRegistry
    {
        private static readonly List<IMatrixPlotterFeature> _features = [];

        /// <summary>All registered features, in the order they were registered.</summary>
        public static IReadOnlyList<IMatrixPlotterFeature> Features => _features.AsReadOnly();

        /// <summary>Raised on the UI thread when <see cref="Features"/> changes.</summary>
        public static event Action? FeaturesChanged;

        /// <summary>
        /// Registers <paramref name="feature"/>. A feature of a type that is already registered is ignored.
        /// Safe to call before the UI is initialized.
        /// </summary>
        /// <returns>Whether the feature was added.</returns>
        public static bool Add(IMatrixPlotterFeature feature)
        {
            ArgumentNullException.ThrowIfNull(feature);
            if (_features.Any(f => f.GetType() == feature.GetType())) return false;
            _features.Add(feature);
            RaiseChanged();
            return true;
        }

        /// <summary>Removes <paramref name="feature"/>.</summary>
        /// <returns>Whether it was registered.</returns>
        public static bool Remove(IMatrixPlotterFeature feature)
        {
            if (!_features.Remove(feature)) return false;
            RaiseChanged();
            return true;
        }

        /// <summary>
        /// Instantiates and registers every exported class of <paramref name="assembly"/> that implements
        /// <see cref="IMatrixPlotterFeature"/>. An incompatible assembly is skipped.
        /// </summary>
        /// <returns>The number of features registered by this call.</returns>
        public static int LoadFromAssembly(Assembly assembly)
        {
            int count = 0;
            try
            {
                foreach (var type in assembly.GetExportedTypes())
                {
                    if (!type.IsClass || type.IsAbstract) continue;
                    if (!typeof(IMatrixPlotterFeature).IsAssignableFrom(type)) continue;
                    if (type.GetConstructor(Type.EmptyTypes) == null) continue;
                    if (Activator.CreateInstance(type) is IMatrixPlotterFeature feature && Add(feature))
                        count++;
                }
            }
            catch { /* skip an unloadable / incompatible assembly */ }
            return count;
        }

        private static void RaiseChanged()
        {
            if (Dispatcher.UIThread.CheckAccess())
                FeaturesChanged?.Invoke();
            else
                Dispatcher.UIThread.Post(() => FeaturesChanged?.Invoke());
        }
    }
}

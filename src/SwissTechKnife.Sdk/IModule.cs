using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SwissTechKnife.Sdk
{
    /// <summary>
    /// Entry point of a module. The host creates one instance per enabled module, on the UI thread,
    /// through a public parameterless constructor named in the package's <c>module.json</c>.
    /// </summary>
    /// <remarks>
    /// Lifecycle: constructor → <see cref="Initialize"/> → <see cref="CreateView"/> (zero or more times) →
    /// <see cref="IDisposable.Dispose"/> when the module is disabled, uninstalled or the host exits.
    /// Keep the constructor and <see cref="Initialize"/> cheap: heavy work belongs on a background thread.
    /// </remarks>
    public interface IModule : IDisposable
    {
        /// <summary>Called once before anything else. Store the context; do not block.</summary>
        void Initialize(IModuleContext context);

        /// <summary>
        /// Builds the module's page. Called the first time the user opens the module; the host keeps the
        /// returned element alive (state is preserved while navigating) until the module is disposed.
        /// </summary>
        FrameworkElement CreateView();
    }

    /// <summary>
    /// Optional: modules that must run without their page open (hooks, tray work, listeners).
    /// Requires <c>"activation": "startup"</c> in <c>module.json</c>; the host then initializes the module
    /// at startup and calls <see cref="Start"/> right after <see cref="IModule.Initialize"/>.
    /// </summary>
    public interface IBackgroundModule : IModule
    {
        /// <summary>Starts background work. Must return quickly.</summary>
        void Start();

        /// <summary>Stops background work. Called before <see cref="IDisposable.Dispose"/>.</summary>
        void Stop();
    }

    /// <summary>
    /// Optional: the module offers customization. Requires <c>"settings": true</c> in <c>module.json</c>
    /// (so the host can show the tab without loading the module). The view appears in the
    /// "Settings" tab of the module's details dialog; changes should apply immediately.
    /// </summary>
    public interface IModuleSettings
    {
        /// <summary>Called the first time the tab opens; the host keeps the element until the module is disposed.</summary>
        FrameworkElement CreateSettingsView();
    }

    /// <summary>
    /// Optional: commands for the module's own notification-area icon, which the user turns on in the module's
    /// settings ("Show icon in the notification area"). The host owns the icon: its menu starts with "Open",
    /// followed by these items. Do not add an Exit/Close item: the module's enable switch controls its lifetime.
    /// </summary>
    public interface IModuleTrayMenu
    {
        /// <summary>
        /// Called on the UI thread every time the menu opens, so items can reflect the current state.
        /// Return new <c>MenuItem</c>/<c>Separator</c> instances each time (an element can have only one parent).
        /// </summary>
        IEnumerable<Control> CreateTrayMenuItems();
    }

    /// <summary>
    /// Optional: the module draws its own notification-area icon (a level, a count, a state) instead of its static tile.
    /// The host still owns the icon: whether it shows, its clicks and its menu do not change. Everything here is
    /// called, and must be raised, on the UI thread. Needs SwissTechKnife 0.7.0 (<c>minHostVersion</c> in the catalog).
    /// </summary>
    public interface IModuleTrayIcon
    {
        /// <summary>Raise when the image or the tooltip changed; the host then reads both again.</summary>
        event EventHandler TrayIconChanged;

        /// <summary>One line shown on hover, up to 63 characters. Null or empty shows the module's name.</summary>
        string TrayToolTip { get; }

        /// <summary>The icon at <paramref name="size"/> × <paramref name="size"/> pixels, or null for the module's tile.</summary>
        ImageSource CreateTrayImage(int size);
    }

    /// <summary>
    /// Optional: the module has a dedicated window of its own, besides its page in the host. Requires
    /// <c>"window": true</c> in <c>module.json</c> (so the host knows without loading the module). Double-clicking
    /// the module's notification-area icon then calls <see cref="ShowWindow"/> instead of opening the host.
    /// </summary>
    public interface IModuleWindow
    {
        /// <summary>Called on the UI thread. Create the window if needed, show it and bring it to the front.</summary>
        void ShowWindow();
    }

    /// <summary>Optional: notified when the module's page is shown or hidden (pause timers while hidden).</summary>
    public interface IModuleViewLifecycle
    {
        void OnViewShown();

        void OnViewHidden();
    }
}

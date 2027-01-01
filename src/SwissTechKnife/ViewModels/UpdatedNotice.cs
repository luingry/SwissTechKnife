using System.Collections.Generic;
using System.Linq;
using SwissTechKnife.Core;

namespace SwissTechKnife.ViewModels
{
    /// <summary>What an automatic update brought, for the popup. A snapshot: showing it is what marks the update as seen.</summary>
    public sealed class UpdatedNotice
    {
        public UpdatedNotice(ModuleItem module, string name, string from, string to, IEnumerable<ReleaseNote> notes, string restartText = null)
        {
            Module = module;
            Title = Strings.Format("UpdatedTitle", name);
            FromText = "v" + from;
            ToText = "v" + to;
            Notes = AutoUpdate.NotesBetween(notes, from, to).Select(n => new ReleaseNoteView(n, false)).ToList();
            RestartText = restartText;
        }

        /// <summary>Null = SwissTechKnife itself.</summary>
        public ModuleItem Module { get; }

        public string Title { get; }

        public string FromText { get; }

        public string ToText { get; }

        public IReadOnlyList<ReleaseNoteView> Notes { get; }

        public bool HasNotes => Notes.Count > 0;

        /// <summary>The new version only runs after a restart; null when it already does.</summary>
        public string RestartText { get; }
    }
}

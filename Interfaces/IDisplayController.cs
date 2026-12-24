using ChurchDisplayApp.Services;
using ChurchDisplayApp.Models;

namespace ChurchDisplayApp.Interfaces
{
    /// <summary>
    /// Interface for controlling display operations from external services like the Remote Control Server.
    /// </summary>
    public interface IDisplayController
    {
        /// <summary>Moves to the next item in the playlist.</summary>
        void Next();
        
        /// <summary>Moves to the previous item in the playlist.</summary>
        void Previous();

        /// <summary>
        /// Starts or resumes media playback and reports whether it really started. Never shows a dialog on the
        /// computer: failures go to the operator's status bar and back to the caller.
        /// </summary>
        RemotePlayOutcome Play();

        /// <summary>Pauses media playback.</summary>
        void Pause();
        
        /// <summary>Stops media playback.</summary>
        void Stop();
        
        /// <summary>Blanks the output display.</summary>
        void Blank();
        
        /// <summary>Sets the application volume (0.0 to 1.0).</summary>
        void SetVolume(double volume);

        /// <summary>Increases the volume by a small step.</summary>
        void VolumeUp();

        /// <summary>Decreases the volume by a small step.</summary>
        void VolumeDown();
        
        /// <summary>
        /// Plays a specific item in the playlist by index. When <paramref name="expectedPlaylistVersion"/> is given
        /// and the playlist has changed since then, nothing is played. A missing file is reported without
        /// changing playback. Never shows a dialog on the computer.
        /// </summary>
        RemotePlayOutcome PlayIndex(int index, int? expectedPlaylistVersion = null);
        
        /// <summary>Gets the current status of the display and playback.</summary>
        RemoteStatus GetStatus();
        
        /// <summary>Gets the items currently in the playlist, with the playlist version, for the remote UI.</summary>
        RemotePlaylist GetPlaylist();

        /// <summary>Stops media playback and plays the Amen resolve chord.</summary>
        void Amen();
    }
}

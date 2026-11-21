using System;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Control;

namespace WorkstationControlServer.SystemActions
{
    public class MediaController
    {
        private GlobalSystemMediaTransportControlsSessionManager? _manager;

        public async void PlayPause()
        {
            await ExecuteAsync(session => session.TryTogglePlayPauseAsync());
        }

        public async void NextTrack()
        {
            await ExecuteAsync(session => session.TrySkipNextAsync());
        }

        public async void PrevTrack()
        {
            await ExecuteAsync(session => session.TrySkipPreviousAsync());
        }

        private async Task ExecuteAsync(
            Func<GlobalSystemMediaTransportControlsSession, IAsyncOperation<bool>> action)
        {
            try
            {
                _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

                GlobalSystemMediaTransportControlsSession session = _manager.GetCurrentSession();
                if (session != null)
                {
                    await action(session);
                }
            }
            catch (Exception exception)
            {
                Console.WriteLine("Помилка керування медіа: " + exception.Message);
            }
        }
    }
}

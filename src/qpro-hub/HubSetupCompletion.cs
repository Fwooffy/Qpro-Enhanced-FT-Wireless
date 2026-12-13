namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    // Opening the window is not completing onboarding. Keep a new user's setup
    // available after an interrupted first run, while honouring existing markers.
    private void CompleteFirstTimeSetup(Action openTracking)
    {
        if (_rememberLaunch && !_previewOnly)
        {
            try { _environment.MarkOpened(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppendLog("Could not save setup completion: " + error.Message);
            }
        }
        openTracking();
    }
}

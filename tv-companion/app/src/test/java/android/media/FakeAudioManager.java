package android.media;

public class FakeAudioManager extends AudioManager {
    public boolean muted;
    public boolean fixedVolume;
    public int muteCalls;
    public int unmuteCalls;

    @Override
    public boolean isVolumeFixed() {
        return fixedVolume;
    }

    @Override
    public boolean isStreamMute(int streamType) {
        return muted;
    }

    @Override
    public void adjustStreamVolume(int streamType, int direction, int flags) {
        if (direction == ADJUST_MUTE) {
            muteCalls++;
            if (!fixedVolume) {
                muted = true;
            }
        } else if (direction == ADJUST_UNMUTE) {
            unmuteCalls++;
            if (!fixedVolume) {
                muted = false;
            }
        }
    }
}

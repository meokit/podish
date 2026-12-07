package org.podish.tests.audioprobe;

import android.app.Activity;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.os.Bundle;
import android.os.SystemClock;
import android.util.Log;
import android.widget.TextView;

/** Ordinary PCM playback, repeated across a real Activity pause/stop/resume. */
public final class AudioProbe extends Activity {
    private static final String TAG = "PodishAudioProbe";
    private static final int RATE = 48000;
    private Thread playback;
    private int generation;

    @Override public void onCreate(Bundle saved) {
        super.onCreate(saved);
        TextView view = new TextView(this);
        view.setText("AudioTrack PCM lifecycle probe");
        setContentView(view);
    }

    @Override public void onResume() {
        super.onResume();
        if (playback != null && playback.isAlive()) {
            Log.e(TAG, "FAIL previous playback still running");
            return;
        }
        final int run = ++generation;
        Log.i(TAG, "RESUME " + run);
        playback = new Thread(() -> {
            try {
                // Exercise repeated create, play, pause, flush, restart, stop and release.
                for (int cycle = 0; cycle < 3; cycle++) playCycle();
                Log.i(TAG, "PASS " + run);
            } catch (Throwable error) {
                Log.e(TAG, "FAIL " + run, error);
            }
        }, "AudioProbeWorker");
        playback.start();
    }

    @Override public void onPause() {
        Log.i(TAG, "PAUSE " + generation);
        super.onPause();
    }

    @Override public void onStop() {
        Log.i(TAG, "STOP " + generation);
        super.onStop();
    }

    private static void require(boolean condition, String message) {
        if (!condition) throw new IllegalStateException(message);
    }

    private static void playCycle() {
        int minimum = AudioTrack.getMinBufferSize(RATE, AudioFormat.CHANNEL_OUT_STEREO,
                AudioFormat.ENCODING_PCM_16BIT);
        require(minimum > 0, "getMinBufferSize: " + minimum);
        AudioTrack track = new AudioTrack.Builder()
                .setAudioAttributes(new AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
                .setAudioFormat(new AudioFormat.Builder().setSampleRate(RATE)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
                .setBufferSizeInBytes(Math.max(minimum, 4096))
                .setTransferMode(AudioTrack.MODE_STREAM).build();
        try {
            require(track.getState() == AudioTrack.STATE_INITIALIZED, "not initialized");
            short[] pcm = new short[960];
            for (int frame = 0; frame < pcm.length / 2; frame++) {
                short sample = (short) (200 * Math.sin(2 * Math.PI * 440 * frame / RATE));
                pcm[2 * frame] = sample;
                pcm[2 * frame + 1] = sample;
            }
            for (int pass = 0; pass < 2; pass++) {
                track.play();
                require(track.getPlayState() == AudioTrack.PLAYSTATE_PLAYING, "not playing");
                for (int i = 0; i < 20; i++) {
                    int written = track.write(pcm, 0, pcm.length, AudioTrack.WRITE_BLOCKING);
                    require(written == pcm.length, "short write: " + written);
                }
                long deadline = SystemClock.elapsedRealtime() + 3000;
                while (track.getPlaybackHeadPosition() == 0 && SystemClock.elapsedRealtime() < deadline)
                    SystemClock.sleep(20);
                require(track.getPlaybackHeadPosition() != 0, "playback head did not advance");
                track.pause();
                require(track.getPlayState() == AudioTrack.PLAYSTATE_PAUSED, "not paused");
                track.flush();
            }
            track.stop();
            require(track.getPlayState() == AudioTrack.PLAYSTATE_STOPPED, "not stopped");
        } finally {
            track.release();
        }
    }
}

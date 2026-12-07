package org.podish.tests.stage2storage;
import android.app.Activity;
import android.os.Bundle;
import android.os.Environment;
import android.util.Log;
import android.os.Process;
import java.io.File;
import java.io.FileOutputStream;
import java.io.FileInputStream;
import java.nio.charset.StandardCharsets;
public final class StorageProbe extends Activity {
    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        try {
            File dir = getExternalFilesDir(null);
            if (dir == null) throw new IllegalStateException("getExternalFilesDir returned null");
            File marker = new File(dir, "podish-stage2-test.txt");
            byte[] expected = "stage2-storage-test".getBytes(StandardCharsets.UTF_8);
            try (FileOutputStream out = new FileOutputStream(marker)) { out.write(expected); }
            byte[] actual = new byte[expected.length];
            try (FileInputStream in = new FileInputStream(marker)) {
                int n = in.read(actual);
                if (n != expected.length || in.read() != -1 || !java.util.Arrays.equals(actual, expected))
                    throw new IllegalStateException("marker readback mismatch");
            }
            Log.i("Stage2Storage", "PASS uid=" + Process.myUid() + " dir=" + dir.getCanonicalPath()
                + " state=" + Environment.getExternalStorageState(dir) + " bytes=" + actual.length);
        } catch (Throwable e) { Log.e("Stage2Storage", "FAIL", e); }
        finish();
    }
}

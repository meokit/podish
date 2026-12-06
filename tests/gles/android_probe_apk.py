"""Build a disposable synthetic Android Activity using standard SDK tools."""
import subprocess
import zipfile

def build_probe(out, sdk, package, activity, source, apk_name, landscape=False):
    work = out / "build"
    work.mkdir()
    classes = work / "classes"
    classes.mkdir()
    jar = sdk / "platforms/android-33/android.jar"
    bt = sdk / "build-tools/35.0.0"
    manifest = work / "AndroidManifest.xml"
    manifest.write_text(f'''<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="{package}">
      <uses-sdk android:minSdkVersion="33" android:targetSdkVersion="33"/>
      <application android:label="Synthetic graphics probe">
        <activity android:name=".{activity.rsplit(".",1)[1]}" android:exported="true" {'android:screenOrientation="landscape"' if landscape else ''}/>
      </application>
    </manifest>''')
    def run(*argv):
        subprocess.run(list(map(str, argv)), check=True, timeout=60)
    run("javac", "-source", "8", "-target", "8", "-cp", jar, "-d", classes,
        source)
    run(bt / "d8", "--lib", jar, "--min-api", "33", "--output", work,
        *[str(path) for path in sorted(classes.rglob("*.class"))])
    unsigned = work / "unsigned.apk"
    run(bt / "aapt2", "link", "-I", jar, "--manifest", manifest, "-o", unsigned)
    with zipfile.ZipFile(unsigned, "a") as z:
        z.write(work / "classes.dex", "classes.dex")
    aligned = work / "aligned.apk"
    run(bt / "zipalign", "-f", "4", unsigned, aligned)
    key = work / "test.keystore"
    # Disposable synthetic test identity, never a user/account key.
    run("keytool", "-genkeypair", "-keystore", key, "-storepass", "android",
        "-keypass", "android", "-alias", "test", "-keyalg", "RSA", "-keysize", "2048",
        "-validity", "30", "-dname", "CN=Synthetic Podish test")
    apk = out / apk_name
    run(bt / "apksigner", "sign", "--ks", key, "--ks-pass", "pass:android",
        "--key-pass", "pass:android", "--out", apk, aligned)
    run(bt / "apksigner", "verify", "--min-sdk-version", "33", "--max-sdk-version", "33", apk)
    return apk

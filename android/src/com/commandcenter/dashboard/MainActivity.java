package com.commandcenter.dashboard;

import android.app.Activity;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.ShortcutInfo;
import android.content.pm.ShortcutManager;
import android.graphics.drawable.Icon;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.webkit.JavascriptInterface;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.net.URL;
import java.util.Collections;
import java.util.concurrent.ExecutorCompletionService;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;

/**
 * Shows the Command Center dashboard (served by the PC app) full screen, in landscape, with the
 * screen kept on. Finds the PC by itself: the last address first, then every address of the
 * phone's own network that answers GET /hello as Command Center.
 *
 * Set the token once: adb shell am start -n com.commandcenter.dashboard/.MainActivity --es token TOKEN
 * Ask to put an icon on the home screen: add --ez pin true (Android shows an "Add" dialog).
 *
 * Screen off: the page calls CommandCenterApp.setScreenOff(true) when nobody uses the PC; the app
 * then turns the backlight to minimum under the page's black overlay. The app keeps running, so
 * the screen comes back as soon as the page sees PC input again. While the PC cannot be found,
 * the screen is black too.
 */
public class MainActivity extends Activity {
    private static final int DEFAULT_PORT = 47124;
    private static final int PROBE_TIMEOUT_MS = 800;
    private static final long RETRY_MS = 10_000;

    private WebView web;
    private SharedPreferences prefs;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private boolean searching;
    private boolean dark;

    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        prefs = getSharedPreferences("dashboard", MODE_PRIVATE);
        readExtras(getIntent());

        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        web = new WebView(this);
        web.setBackgroundColor(0xFF0F1115);
        WebSettings s = web.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setCacheMode(WebSettings.LOAD_NO_CACHE);
        web.setWebViewClient(new WebViewClient() {
            @Override
            public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
                if (request.isForMainFrame())
                    connect();
            }
        });
        web.addJavascriptInterface(new Bridge(), "CommandCenterApp");
        setContentView(web);
        connect();
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        if (readExtras(intent))
            connect();
    }

    @Override
    protected void onResume() {
        super.onResume();
        hideSystemBars();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus)
            hideSystemBars();
    }

    @Override
    protected void onDestroy() {
        worker.shutdownNow();
        ui.removeCallbacksAndMessages(null);
        web.destroy();
        super.onDestroy();
    }

    /** "token" and "url" extras from adb. Returns true if something was set. */
    private boolean readExtras(Intent intent) {
        if (intent == null)
            return false;
        SharedPreferences.Editor e = prefs.edit();
        boolean changed = false;
        String token = intent.getStringExtra("token");
        if (token != null) { e.putString("token", token.trim()); changed = true; }
        String url = intent.getStringExtra("url");
        if (url != null) { e.putString("base", url.trim().replaceAll("/+$", "")); changed = true; }
        e.apply();
        if (intent.getBooleanExtra("pin", false))
            requestHomeScreenIcon();
        return changed;
    }

    private void requestHomeScreenIcon() {
        ShortcutManager sm = getSystemService(ShortcutManager.class);
        if (sm == null || !sm.isRequestPinShortcutSupported())
            return;
        Intent open = new Intent(this, MainActivity.class).setAction(Intent.ACTION_MAIN);
        ShortcutInfo info = new ShortcutInfo.Builder(this, "dashboard")
            .setShortLabel("Command Center")
            .setIcon(Icon.createWithResource(this, R.drawable.ic_launcher))
            .setIntent(open)
            .build();
        sm.requestPinShortcut(info, null);
    }

    private void connect() {
        if (searching)
            return;
        searching = true;
        ui.removeCallbacksAndMessages(null);
        if (!dark)
            showMessage("Looking for the PC…");
        worker.execute(() -> {
            String base = findPc();
            ui.post(() -> {
                searching = false;
                if (base == null) {
                    // PC off or asleep: nobody is at it, so the screen goes black until it is back.
                    showMessage("");
                    setScreenOff(true);
                    ui.postDelayed(this::connect, RETRY_MS);
                    return;
                }
                setScreenOff(false);
                prefs.edit().putString("base", base).apply();
                String token = prefs.getString("token", "");
                web.loadUrl(base + "/" + (token.isEmpty() ? "" : "#token=" + token));
            });
        });
    }

    /** Called by the page (JavaScript) when it shows or hides its black overlay. */
    public final class Bridge {
        @JavascriptInterface
        public void setScreenOff(boolean off) {
            ui.post(() -> MainActivity.this.setScreenOff(off));
        }
    }

    private void setScreenOff(boolean off) {
        dark = off;
        WindowManager.LayoutParams lp = getWindow().getAttributes();
        lp.screenBrightness = off ? 0.0f : WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE;
        getWindow().setAttributes(lp);
    }

    private void showMessage(String text) {
        web.loadDataWithBaseURL(null,
            "<html><body style='margin:0;background:" + (text.isEmpty() ? "#000" : "#0f1115") + ";color:#8b919c;font-family:sans-serif;"
                + "display:flex;align-items:center;justify-content:center;height:100vh;font-size:20px'>"
                + text + "</body></html>",
            "text/html", "utf-8", null);
    }

    // ---- finding the PC (background thread) ----

    private String findPc() {
        String saved = prefs.getString("base", null);
        if (saved != null && probe(saved))
            return saved;

        int port = DEFAULT_PORT;
        if (saved != null) {
            try { port = new URL(saved).getPort(); } catch (Exception ignored) { }
            if (port <= 0) port = DEFAULT_PORT;
        }
        String prefix = networkPrefix();
        if (prefix == null)
            return null;

        ExecutorService pool = Executors.newFixedThreadPool(48);
        try {
            ExecutorCompletionService<String> done = new ExecutorCompletionService<>(pool);
            for (int i = 1; i < 255; i++) {
                final String base = "http://" + prefix + i + ":" + port;
                done.submit(() -> probe(base) ? base : null);
            }
            for (int i = 1; i < 255; i++) {
                Future<String> f = done.take();
                String found = f.get();
                if (found != null)
                    return found;
            }
        } catch (Exception ignored) {
        } finally {
            pool.shutdownNow();
        }
        return null;
    }

    /** True if base answers GET /hello as Command Center (and as the same PC as before, if known). */
    private boolean probe(String base) {
        HttpURLConnection c = null;
        try {
            c = (HttpURLConnection) new URL(base + "/hello").openConnection();
            c.setConnectTimeout(PROBE_TIMEOUT_MS);
            c.setReadTimeout(PROBE_TIMEOUT_MS);
            if (c.getResponseCode() != 200)
                return false;
            JSONObject hello = new JSONObject(read(c.getInputStream()));
            if (!"command-center".equals(hello.optString("app")))
                return false;
            String machine = hello.optString("machine");
            String known = prefs.getString("machine", null);
            if (known != null && !known.equalsIgnoreCase(machine))
                return false;
            if (known == null && !machine.isEmpty())
                prefs.edit().putString("machine", machine).apply();
            return true;
        } catch (Exception e) {
            return false;
        } finally {
            if (c != null) c.disconnect();
        }
    }

    private static String read(InputStream in) throws Exception {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        byte[] buf = new byte[4096];
        int n;
        while ((n = in.read(buf)) > 0 && out.size() < 16384)
            out.write(buf, 0, n);
        in.close();
        return out.toString("UTF-8");
    }

    /** "192.168.1." for the phone's Wi-Fi address, or null. */
    private static String networkPrefix() {
        try {
            for (NetworkInterface ni : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                if (!ni.isUp() || ni.isLoopback())
                    continue;
                for (InetAddress a : Collections.list(ni.getInetAddresses())) {
                    if (a instanceof Inet4Address && a.isSiteLocalAddress()) {
                        String ip = a.getHostAddress();
                        if (ni.getName().startsWith("wlan") || ni.getName().startsWith("eth"))
                            return ip.substring(0, ip.lastIndexOf('.') + 1);
                    }
                }
            }
        } catch (Exception ignored) {
        }
        return null;
    }

    // ---- full screen ----

    @SuppressWarnings("deprecation")
    private void hideSystemBars() {
        Window w = getWindow();
        if (Build.VERSION.SDK_INT >= 30) {
            w.setDecorFitsSystemWindows(false);
            WindowInsetsController c = w.getInsetsController();
            if (c != null) {
                c.hide(WindowInsets.Type.systemBars());
                c.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            }
        } else {
            w.getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                | View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION);
        }
        if (Build.VERSION.SDK_INT >= 28)
            w.getAttributes().layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
    }
}

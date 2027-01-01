package dev.landon.board;

import android.app.Activity;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.webkit.JavascriptInterface;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.widget.TextView;
import java.security.SecureRandom;

/**
 * The Among Us tournament board on the TV: finds The Button on the PC and shows its board page (ui/tv.html) full
 * screen. All the drawing is the page's, so a new look comes with The Button and this app stays as it is.
 */
public final class BoardActivity extends Activity {
    private FrameLayout root;
    private WebView web;
    private TextView said;
    private SharedPreferences kept;
    private volatile boolean inFront;
    private volatile int search;             // the search running now; an older one stops when it changes
    private boolean showing;
    private String shownFrom = "";           // the PC the page came from

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        kept = getSharedPreferences("board", MODE_PRIVATE);
        if (kept.getString("key", "").length() < 24) {
            StringBuilder k = new StringBuilder();
            byte[] r = new byte[24];
            new SecureRandom().nextBytes(r);
            for (byte x : r) k.append(String.format("%02x", x & 255));
            kept.edit().putString("key", k.toString()).apply();
        }
        root = new FrameLayout(this);
        root.setBackgroundColor(Color.rgb(7, 9, 13));
        said = new TextView(this);
        said.setTextColor(Color.rgb(242, 244, 247));
        said.setTextSize(24);
        said.setGravity(Gravity.CENTER);
        said.setLineSpacing(0, 1.3f);
        int side = (int) (80 * getResources().getDisplayMetrics().density);
        said.setPadding(side, 0, side, 0);
        root.addView(said);
        setContentView(root);
    }

    @Override protected void onStart() {
        super.onStart();
        inFront = true;
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_FULLSCREEN
            | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
        if (web != null) { web.onResume(); web.resumeTimers(); }
        if (!showing) look();
    }

    /** Behind another app the page stops asking the PC, and comes back where it was. */
    @Override protected void onStop() {
        super.onStop();
        inFront = false;
        search++;
        awake(false);
        if (web != null) { web.onPause(); web.pauseTimers(); }
    }

    @Override protected void onDestroy() {
        closePage();
        super.onDestroy();
    }

    /** Looks for the PC until it's found: where it was last time first, then by asking the network. */
    private void look() {
        final int mine = ++search;
        showing = false;
        if (web == null) say("Looking for The Button on your PC\u2026");
        new Thread(new Runnable() {
            @Override public void run() {
                long started = System.nanoTime();
                boolean told = false;
                while (inFront && mine == search) {
                    String last = kept.getString("at", "");
                    String at = last.length() > 0 && Finder.answers(last, 1200) ? last : Finder.ask(Finder.everyone(), Finder.PORT, 1500);
                    if (at != null) {
                        final String found = at;
                        kept.edit().putString("at", found).apply();
                        runOnUiThread(new Runnable() { @Override public void run() { if (inFront && mine == search) open(found); } });
                        return;
                    }
                    if (!told && System.nanoTime() - started > 8000000000L) {
                        told = true;
                        runOnUiThread(new Runnable() { @Override public void run() {
                            if (mine == search && web == null) say("Can't find The Button yet.\n\nOn your PC, open The Button and turn on TV board in Settings.\nThe PC and this TV have to be on the same network.");
                        } });
                    }
                    try { Thread.sleep(2000); } catch (InterruptedException e) { return; }
                }
            }
        }, "finder").start();
    }

    private void open(String at) {
        showing = true;
        // The same PC is back (The Button was closed for a while): the page there goes on by itself.
        if (web != null && at.equals(shownFrom)) return;
        shownFrom = at;
        if (web == null) {
            web = new WebView(this);
            web.setBackgroundColor(Color.rgb(7, 9, 13));
            web.getSettings().setJavaScriptEnabled(true);
            web.getSettings().setAllowFileAccess(false);
            web.getSettings().setAllowContentAccess(false);
            web.getSettings().setTextZoom(100);
            web.addJavascriptInterface(new Page(), "TvApp");
            web.setWebViewClient(new WebViewClient() {
                // The page has no links: nothing else ever opens here.
                @Override public boolean shouldOverrideUrlLoading(WebView v, WebResourceRequest r) { return true; }
                @Override public void onReceivedError(WebView v, WebResourceRequest r, WebResourceError e) {
                    if (r.isForMainFrame()) retry();
                }
                // Fire OS took the page's memory: make a new one instead of closing with it.
                @Override public boolean onRenderProcessGone(WebView v, RenderProcessGoneDetail d) { retry(); return true; }
            });
            root.addView(web, 0);
        }
        said.setVisibility(View.GONE);
        web.resumeTimers();
        web.loadUrl("http://" + at + "/#key=" + kept.getString("key", "") + "&name=" + Uri.encode(tvName()));
        web.requestFocus();
    }

    /** The page is gone: says so, and looks for the PC again in a moment. Later, since the page itself is what calls this. */
    private void retry() {
        showing = false;
        root.post(new Runnable() { @Override public void run() {
            closePage();
            say("Looking for The Button on your PC\u2026");
            root.postDelayed(new Runnable() { @Override public void run() { if (inFront && !showing) look(); } }, 2000);
        } });
    }

    private void closePage() {
        showing = false;
        if (web == null) return;
        root.removeView(web);
        web.destroy();
        web = null;
    }

    private void say(String text) { said.setText(text); said.setVisibility(View.VISIBLE); }

    private String tvName() {
        String n = Build.VERSION.SDK_INT >= 25 ? Settings.Global.getString(getContentResolver(), "device_name") : null;
        return n == null || n.trim().isEmpty() ? "The TV" : n;
    }

    private void awake(boolean on) {
        if (on) getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        else getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
    }

    /** What the page may ask of the app (on a thread of its own). */
    private final class Page {
        /** No answer for a while: the PC may have a new address. The page stays until it's found. */
        @JavascriptInterface public void lost() {
            runOnUiThread(new Runnable() { @Override public void run() { if (inFront && showing) look(); } });
        }

        /** A lobby is open (or was lately): the screen stays on. */
        @JavascriptInterface public void awake(final boolean on) {
            runOnUiThread(new Runnable() { @Override public void run() { BoardActivity.this.awake(on && inFront); } });
        }
    }
}

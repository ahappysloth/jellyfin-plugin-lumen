package io.turnal.lumen.tv;

import android.app.Activity;
import java.util.Scanner;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.os.Bundle;
import android.view.KeyEvent;
import android.view.View;
import android.view.ViewGroup;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.FrameLayout;
import android.widget.ProgressBar;
import android.view.Gravity;
import android.widget.TextView;

public final class MainActivity extends Activity {
    private SharedPreferences settings;
    private Updates updates;
    private String pageState;
    private WebView browser;
    private boolean connecting;
    private Discovery discovery;
    private boolean active;
    private View fullscreen;
    private WebChromeClient.CustomViewCallback exitFullscreen;

    @Override protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        settings = getPreferences(MODE_PRIVATE);
        updates = new Updates(this, settings);
        try (Scanner script = new Scanner(getResources().openRawResource(R.raw.page), "UTF-8")) {
            pageState = script.useDelimiter("\\A").next();
        }
        String address = settings.getString("server", "");
        if (address.isEmpty()) setup("", null);
        else connect(address);
    }

    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (focused) getWindow().getDecorView().setSystemUiVisibility(
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_FULLSCREEN
                | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION);
    }

    void offerWhenIdle(Runnable offer, Runnable notifyOnly) {
        WebView web = browser;
        if (web == null) {
            offer.run();
            return;
        }
        // Avoid taking the remote away from a movie, a dialog or sign-in.
        web.evaluateJavascript(pageState, page -> {
            if (browser == web && fullscreen == null && "\"home\"".equals(page)) offer.run();
            else notifyOnly.run();
        });
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == Updates.PERMISSION) updates.install(false);
    }

    private void setup(String address, String error) {
        stopDiscovery();
        closeBrowser();
        setContentView(R.layout.setup);
        EditText field = findViewById(R.id.address);
        field.setText(address);
        if (error != null) ((TextView) findViewById(R.id.message)).setText(error);
        field.setOnEditorActionListener((v, action, event) -> {
            connect(field.getText().toString());
            return true;
        });
        findViewById(R.id.updates).setOnClickListener(v -> updates.check(true));
        View connect = findViewById(R.id.connect);
        connect.setOnClickListener(v -> connect(field.getText().toString()));
        Button search = findViewById(R.id.search);
        search.setOnClickListener(v -> discover());
        if (address.isEmpty()) search.requestFocus();
        else connect.requestFocus();
        if (active) discover();
    }

    private void discover() {
        if (discovery != null) return;
        Button search = findViewById(R.id.search);
        LinearLayout servers = findViewById(R.id.servers);
        servers.removeAllViews();
        search.setText("Looking for Jellyfin…");
        Discovery current = new Discovery();
        discovery = current;
        new Thread(() -> {
            current.search((name, address) -> runOnUiThread(() -> {
                if (discovery != current) return;
                View row = getLayoutInflater().inflate(R.layout.server, servers, false);
                ((TextView) row.findViewById(R.id.serverName)).setText(name);
                ((TextView) row.findViewById(R.id.serverAddress)).setText(address);
                row.setOnClickListener(v -> connect(address));
                servers.addView(row);
                if (servers.getChildCount() == 1 && search.hasFocus()) row.requestFocus();
            }));
            runOnUiThread(() -> {
                if (discovery != current) return;
                discovery = null;
                search.setText(servers.getChildCount() == 0 ? "No servers found · Search again" : "Search again");
            });
        }, "Jellyfin discovery").start();
    }

    private void stopDiscovery() {
        if (discovery != null) discovery.cancel();
        discovery = null;
    }

    private void connect(String address) {
        Server server;
        try {
            server = new Server(address);
        } catch (IllegalArgumentException invalid) {
            setup(address, "Use HTTPS or http:// with a private IPv4 address. Leave out login and query details.");
            return;
        }

        stopDiscovery();
        WebView web = new WebView(this);
        browser = web;
        connecting = true;
        web.setBackgroundColor(Color.rgb(15, 15, 15));
        WebSettings prefs = web.getSettings();
        prefs.setJavaScriptEnabled(true);
        prefs.setDomStorageEnabled(true);
        prefs.setAllowFileAccess(false);
        prefs.setAllowContentAccess(false);
        prefs.setMediaPlaybackRequiresUserGesture(false);
        web.setWebChromeClient(new WebChromeClient() {
            @Override public void onShowCustomView(View view, CustomViewCallback callback) {
                if (fullscreen != null) {
                    callback.onCustomViewHidden();
                    return;
                }
                fullscreen = view;
                exitFullscreen = callback;
                addContentView(view, new FrameLayout.LayoutParams(-1, -1));
                view.requestFocus();
            }

            @Override public void onHideCustomView() {
                hideVideo();
            }
        });
        ProgressBar loading = new ProgressBar(this);
        web.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                return request.isForMainFrame() && !server.allows(request.getUrl().toString());
            }

            // The manifest must allow cleartext for user-supplied LAN addresses. Only the selected
            // origin can load HTTP resources. External artwork and trailers still require HTTPS.
            @Override public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
                if ("http".equalsIgnoreCase(request.getUrl().getScheme())
                        && !server.allows(request.getUrl().toString())) {
                    return new WebResourceResponse("text/plain", "UTF-8", 403, "Forbidden", null, null);
                }
                return null;
            }

            @Override public void onPageFinished(WebView view, String url) {
                if (browser == view && server.allows(url)
                        && android.net.Uri.parse(url).getPath().startsWith(server.web.getPath())) {
                    connecting = false;
                    loading.setVisibility(View.GONE);
                    settings.edit().putString("server", server.web.toString()).apply();
                    view.requestFocus();
                }
            }

            private void failed(WebResourceRequest request, String message) {
                if (request.isForMainFrame()) web.post(() -> {
                    if (browser == web) setup(address, message);
                });
            }

            @Override public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
                failed(request, "Couldn’t reach Jellyfin. Check the address and connection.");
            }

            @Override public void onReceivedHttpError(WebView view, WebResourceRequest request, WebResourceResponse response) {
                failed(request, "Server returned HTTP " + response.getStatusCode() + ". Check the address.");
            }
        });
        FrameLayout frame = new FrameLayout(this);
        frame.addView(web);
        frame.addView(loading, new FrameLayout.LayoutParams(-2, -2, Gravity.CENTER));
        setContentView(frame);
        web.postDelayed(() -> {
            if (browser == web && loading.getVisibility() == View.VISIBLE) {
                setup(address, "Jellyfin took too long to open. Try again.");
            }
        }, 30000);
        web.requestFocus();
        // Set Jellyfin's layout before its first script runs, in this app's storage for the selected origin.
        web.loadDataWithBaseURL(server.web.resolve("../").toString(),
                "<script>localStorage.setItem('layout','tv');location.replace('web/')</script>",
                "text/html", "utf-8", null);
    }

    private void hideVideo() {
        if (fullscreen == null) return;
        ((ViewGroup) fullscreen.getParent()).removeView(fullscreen);
        fullscreen = null;
        exitFullscreen.onCustomViewHidden();
        exitFullscreen = null;
        browser.requestFocus();
    }

    @Override public boolean onKeyLongPress(int key, KeyEvent event) {
        if (key == KeyEvent.KEYCODE_BACK && browser != null) {
            setup(settings.getString("server", ""), null);
            return true;
        }
        return super.onKeyLongPress(key, event);
    }

    @Override public void onBackPressed() {
        if (fullscreen != null) {
            hideVideo();
        } else if (browser == null) {
            finish();
        } else if (connecting) {
            setup(settings.getString("server", ""), null);
        } else {
            // Let the TV layout close its own panels and unwind the player before leaving the app.
            WebView web = browser;
            web.evaluateJavascript(pageState, page -> {
                if (browser != web) return;
                if ("\"login\"".equals(page)) setup(settings.getString("server", ""), null);
                else {
                    web.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_ESCAPE));
                    web.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_ESCAPE));
                }
            });
        }
    }

    @Override protected void onPause() {
        active = false;
        stopDiscovery();
        updates.pause();
        if (browser != null) {
            browser.evaluateJavascript("document.querySelectorAll('video,audio').forEach(v=>v.pause())", null);
            browser.onPause();
        }
        super.onPause();
    }

    @Override protected void onResume() {
        super.onResume();
        active = true;
        updates.resume();
        if (browser != null) browser.onResume();
        else discover();
    }

    private void closeBrowser() {
        if (browser == null) return;
        hideVideo();
        WebView old = browser;
        browser = null;
        ((ViewGroup) old.getParent()).removeView(old);
        old.destroy();
    }

    @Override protected void onDestroy() {
        closeBrowser();
        super.onDestroy();
    }
}

// Added to jellyfin-web's page, where anyone can read it, so it names nothing: these comments are
// left out of what is sent. Once someone is signed in it asks for the page again with their login,
// and runs the script that answers. Without a valid login the answer is the page, and nothing runs.
(function () {
    var timer = setInterval(function () {
        var client = window.ApiClient;
        if (!client || !client.accessToken || !client.accessToken()) {
            return;
        }

        clearInterval(timer);
        var headers = { Accept: 'text/javascript' };
        client.setRequestHeaders(headers);
        fetch('index.html', { headers: headers, cache: 'no-store' }).then(function (response) {
            return /javascript/.test(response.headers.get('Content-Type')) ? response.text() : '';
        }).then(function (code) {
            var script = document.createElement('script');
            script.textContent = code;
            document.head.appendChild(script);
        });
    }, 500);
}());

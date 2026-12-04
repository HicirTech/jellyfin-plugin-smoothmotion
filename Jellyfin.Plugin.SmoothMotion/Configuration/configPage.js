const SmoothMotionConfig = {
    pluginUniqueId: 'd583e537-3648-4ba9-b1fc-baaa819c1b17',
    fields: ['WorkerAddress', 'WorkerToken', 'ServerAddress']
};

export default function (view) {
    const form = view.querySelector('#SmoothMotionConfigForm');
    const status = view.querySelector('#SmoothMotionStatus');
    const url = ApiClient.getUrl('Plugins/' + SmoothMotionConfig.pluginUniqueId + '/Configuration');

    view.addEventListener('viewshow', function () {
        ApiClient.getJSON(url).then(function (config) {
            SmoothMotionConfig.fields.forEach(function (name) {
                form.querySelector('#' + name).value = config[name] || '';
            });
        }, function () {
            status.textContent = 'Could not read the settings.';
        });
    });

    form.addEventListener('submit', function (event) {
        event.preventDefault();
        ApiClient.getJSON(url).then(function (config) {
            SmoothMotionConfig.fields.forEach(function (name) {
                config[name] = form.querySelector('#' + name).value.trim();
            });
            return ApiClient.ajax({ type: 'POST', url: url, data: JSON.stringify(config), contentType: 'application/json' });
        }).then(function () {
            status.textContent = 'Saved.';
        }, function () {
            status.textContent = 'Could not save the settings.';
        });
    });
}

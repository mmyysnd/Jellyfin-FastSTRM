export default function (view) {
    'use strict';

    var pluginId = 'a1b2c3d4-5678-9abc-def0-123456789abc';

    // ── DOM references ──
    var lblTotal = view.querySelector('#lblSummaryTotal');
    var lblProbed = view.querySelector('#lblSummaryProbed');
    var lblUnprobed = view.querySelector('#lblSummaryUnprobed');
    var selectMode = view.querySelector('#selectProbeMode');
    var btnStart = view.querySelector('#btnStartProbe');
    var btnStop = view.querySelector('#btnStopProbe');
    var lblStatus = view.querySelector('#lblTaskStatus');
    var progressBar = view.querySelector('#probeProgressBar');
    var lblCurrentItem = view.querySelector('#lblCurrentItem');
    var chkAutoProbe = view.querySelector('#chkEnableAutoProbe');
    var txtProbeIntervalMs = view.querySelector('#txtProbeIntervalMs');
    var txtProbeBatchSize = view.querySelector('#txtProbeBatchSize');
    var txtProbeBatchPauseSeconds = view.querySelector('#txtProbeBatchPauseSeconds');
    var form = view.querySelector('.fastStrmConfigurationForm');

    var stateMap = { Idle: '空闲', Running: '运行中', Stopping: '停止中' };
    var pollTimer = null;
    var statusRequestId = 0;
    var isViewActive = false;
    var wasProbeActive = false;

    // ── Helpers ──

    function apiGet(path) {
        return ApiClient.ajax({ url: ApiClient.getUrl(path), type: 'GET', dataType: 'json' });
    }

    function apiPost(path) {
        return ApiClient.ajax({ url: ApiClient.getUrl(path), type: 'POST' });
    }

    function parseNonNegativeInt(value) {
        var parsed = parseInt(value, 10);
        return isNaN(parsed) || parsed < 0 ? 0 : parsed;
    }

    function formatApiError(err, fallback) {
        var status = err && err.status;
        if (status === 409) {
            return '已有探测任务正在运行或停止中，请稍后再试。';
        }
        if (status === 400) {
            return '请求参数无效，请检查选项后重试。';
        }
        if (status) {
            return fallback + ' (HTTP ' + status + ')';
        }
        return fallback;
    }

    function showErrorAlert(message) {
        if (window.Dashboard && typeof window.Dashboard.alert === 'function') {
            Dashboard.alert(message);
        }
    }

    // ── Data loading ──

    function loadSummary() {
        return apiGet('FastStrm/Summary')
            .then(function (data) {
                lblTotal.textContent = data.Total;
                lblProbed.textContent = data.Probed;
                lblUnprobed.textContent = data.Unprobed;
            })
            .catch(function () {
                lblTotal.textContent = '-';
                lblProbed.textContent = '-';
                lblUnprobed.textContent = '-';
            });
    }

    function loadStatus() {
        if (!isViewActive) {
            return;
        }

        stopPolling();
        var requestId = ++statusRequestId;
        return apiGet('FastStrm/Probe/Status')
            .then(function (data) {
                if (requestId !== statusRequestId) {
                    return;
                }

                var state = data.State;
                var isActive = state === 'Running' || state === 'Stopping';
                var refreshSummary = wasProbeActive && !isActive;
                wasProbeActive = isActive;

                lblStatus.textContent = '执行状态: ' + (stateMap[state] || state);
                lblCurrentItem.textContent = data.CurrentItem || '-';

                var pct = data.Total > 0 ? Math.round((data.Processed / data.Total) * 100) : 0;
                progressBar.style.width = pct + '%';

                btnStart.style.display = isActive ? 'none' : 'inline-flex';
                btnStop.style.display = isActive ? 'inline-flex' : 'none';
                btnStop.disabled = state === 'Stopping';

                if (isActive) {
                    pollTimer = setTimeout(loadStatus, 1500);
                } else if (refreshSummary) {
                    loadSummary();
                }
            })
            .catch(function (err) {
                if (requestId === statusRequestId) {
                    lblStatus.textContent = formatApiError(err, '执行状态: 获取失败');
                }
            });
    }

    function loadConfig() {
        return ApiClient.getPluginConfiguration(pluginId)
            .then(function (config) {
                chkAutoProbe.checked = Boolean(config.EnableAutoProbe);
                txtProbeIntervalMs.value = config.ProbeIntervalMs != null ? config.ProbeIntervalMs : 0;
                txtProbeBatchSize.value = config.ProbeBatchSize != null ? config.ProbeBatchSize : 0;
                txtProbeBatchPauseSeconds.value = config.ProbeBatchPauseSeconds != null ? config.ProbeBatchPauseSeconds : 0;
            })
            .catch(function (err) {
                showErrorAlert(formatApiError(err, '加载插件配置失败，请刷新页面重试。'));
            });
    }

    // ── Polling ──

    function stopPolling() {
        clearTimeout(pollTimer);
        pollTimer = null;
    }

    function postProbeAction(path, errorFallback, startsProbe) {
        return apiPost(path)
            .then(function () {
                if (startsProbe) {
                    wasProbeActive = true;
                }
            })
            .catch(function (err) {
                showErrorAlert(formatApiError(err, errorFallback));
            })
            .then(loadStatus);
    }

    // ── Event handlers ──

    btnStart.addEventListener('click', function () {
        postProbeAction(
            'FastStrm/Probe/Start?mode=' + encodeURIComponent(selectMode.value),
            '启动预探测任务失败。',
            true
        );
    });

    btnStop.addEventListener('click', function () {
        postProbeAction('FastStrm/Probe/Stop', '停止预探测任务失败。');
    });

    form.addEventListener('submit', function (e) {
        e.preventDefault();
        ApiClient.getPluginConfiguration(pluginId)
            .then(function (config) {
                config.EnableAutoProbe = chkAutoProbe.checked;
                config.ProbeIntervalMs = parseNonNegativeInt(txtProbeIntervalMs.value);
                config.ProbeBatchSize = parseNonNegativeInt(txtProbeBatchSize.value);
                config.ProbeBatchPauseSeconds = parseNonNegativeInt(txtProbeBatchPauseSeconds.value);
                return ApiClient.updatePluginConfiguration(pluginId, config);
            })
            .then(function () {
                Dashboard.processPluginConfigurationUpdateResult();
            })
            .catch(function (err) {
                showErrorAlert(formatApiError(err, '保存插件配置失败，请稍后重试。'));
            });
    });

    // ── Page lifecycle ──

    view.addEventListener('viewshow', function () {
        isViewActive = true;
        wasProbeActive = false;
        loadSummary();
        loadStatus();
        loadConfig();
    });

    view.addEventListener('viewhide', function () {
        isViewActive = false;
        statusRequestId++;
        stopPolling();
    });
}

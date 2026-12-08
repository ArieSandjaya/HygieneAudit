function ReportsViewModel() {
    var self = this;
    self.rows = ko.observableArray([]);
    self.ps = new PagedSorted(self.rows, 10);
    self.summary = ko.observable(null);
    self.filter = {
        status: ko.observable('all'),
        type: ko.observable('all'),
        result: ko.observable('all'),
        search: ko.observable(''),
        from: ko.observable(''),
        to: ko.observable('')
    };

    function queryString() {
        return 'status=' + encodeURIComponent(self.filter.status()) +
            '&type=' + encodeURIComponent(self.filter.type()) +
            '&result=' + encodeURIComponent(self.filter.result()) +
            '&search=' + encodeURIComponent(self.filter.search()) +
            '&dateFrom=' + encodeURIComponent(self.filter.from()) +
            '&dateTo=' + encodeURIComponent(self.filter.to());
    }

    self.exportUrl = ko.computed(function () {
        return '/api/reports/export-excel?' + queryString();
    });

    self.rangeInvalid = ko.computed(function () {
        return !!self.filter.from() && !!self.filter.to() && self.filter.from() > self.filter.to();
    });

    self.loadReport = function () {
        if (self.rangeInvalid()) {
            showToast('Tanggal "Dari" tidak boleh setelah "Sampai".', 'error');
            return;
        }
        $.getJSON('/api/reports/latest-per-tenant?' + queryString()).done(function (data) {
            self.rows(data.rows || []);
            self.summary(data.summary || null);
        }).fail(function () {
            showToast('Gagal memuat laporan.', 'error');
        });
    };

    self.clearDates = function () {
        self.filter.from('');
        self.filter.to('');
        self.loadReport();
    };

    self.loadReport();
}

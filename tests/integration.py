"""Wire tests against the built .NET executables and disposable SQLite databases."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import http.client
import json
from pathlib import Path
from queue import Queue
import sqlite3
import subprocess
from tempfile import TemporaryDirectory
from threading import Barrier, Thread
import unittest
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
API = ROOT / "src/Receiver.Api/bin/Release/net10.0/Receiver.Api.dll"
WORKER = ROOT / "src/Ingestor.Worker/bin/Release/net10.0/Ingestor.Worker.dll"


@contextmanager
def server(database):
    lines = Queue()
    process = subprocess.Popen(
        ["dotnet", str(API), "--port", "0", "--db", str(database)],
        cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
    )
    log = []

    def read_output():
        for line in process.stdout:
            log.append(line.strip())
            if line.startswith("API_READY "):
                lines.put(line.removeprefix("API_READY ").strip())
        lines.put(None)

    reader = Thread(target=read_output, daemon=True)
    reader.start()
    try:
        endpoint = lines.get(timeout=15)
        if endpoint is None:
            raise RuntimeError("API exited before startup\n" + "\n".join(log))
        yield endpoint
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=7)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=7)
        reader.join(timeout=3)
        process.stdout.close()


def request(endpoint, method, path, data=None):
    url = urlsplit(endpoint)
    connection = http.client.HTTPConnection(url.hostname, url.port, timeout=15)
    try:
        if data is None:
            connection.request(method, path)
        else:
            connection.request(method, path, json.dumps(data), {"Content-Type": "application/json"})
        response = connection.getresponse()
        return response.status, json.loads(response.read())
    finally:
        connection.close()


def row(number, tenant, revenue="120.34", expenses="10.03", period="01.2024"):
    return {
        "rowNumber": number, "tenantId": str(tenant), "period": period,
        "revenue": revenue, "expenses": expenses,
    }


def worker(endpoint, file):
    return subprocess.run(
        ["dotnet", str(WORKER), str(file), endpoint + "/api/financial-data"],
        cwd=ROOT, capture_output=True, text=True, timeout=25, check=False,
    )


class WireTests(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.db = Path(directory.name) / "ledger.sqlite3"

    def test_csv_worker_receipt_and_restart(self):
        with server(self.db) as endpoint:
            first = worker(endpoint, ROOT / "samples/monthly.csv")
            self.assertEqual(first.returncode, 2, first.stderr)
            receipt = json.loads(first.stdout)
            self.assertEqual(
                [item["status"] for item in receipt["rows"]],
                ["inserted", "duplicate", "conflict", "invalid", "inserted", "invalid", "invalid"],
            )
            self.assertEqual([item["rowNumber"] for item in receipt["rows"]], list(range(2, 9)))
            self.assertEqual(receipt["counts"], {"inserted": 2, "duplicate": 1, "conflict": 1, "invalid": 3})
            second = worker(endpoint, ROOT / "samples/monthly.csv")
            self.assertEqual(second.returncode, 2, second.stderr)
            self.assertEqual(json.loads(second.stdout), receipt)
        with server(self.db) as endpoint:
            status, persisted = request(endpoint, "GET", "/api/imports/" + receipt["importKey"])
            self.assertEqual((status, persisted), (200, receipt))
            status, records = request(endpoint, "GET", "/api/financial-data?tenantId=101")
            self.assertEqual(status, 200)
            self.assertEqual(len(records), 1)
            self.assertEqual(records[0]["revenueCents"], 15000050)
            self.assertEqual(records[0]["expensesCents"], 7500000)

    def test_same_concurrent_request_returns_one_identical_receipt(self):
        with server(self.db) as endpoint:
            payload = {"importKey": "wire-race", "rows": [row(2, 201)]}
            barrier = Barrier(2)

            def send():
                barrier.wait(timeout=5)
                return request(endpoint, "POST", "/api/financial-data", payload)

            with ThreadPoolExecutor(max_workers=2) as pool:
                tasks = [pool.submit(send) for _ in range(2)]
                responses = [task.result(timeout=17) for task in tasks]
            self.assertEqual(sorted(result[0] for result in responses), [200, 201])
            self.assertEqual(responses[0][1], responses[1][1])
            self.assertEqual(responses[0][1]["counts"]["inserted"], 1)

            payload["rows"][0]["revenue"] = "130.00"
            status, _ = request(endpoint, "POST", "/api/financial-data", payload)
            self.assertEqual(status, 409)

    def test_distinct_concurrent_keys_cannot_overwrite_the_winning_row(self):
        with server(self.db) as endpoint:
            barrier = Barrier(2)

            def send(key, revenue):
                barrier.wait(timeout=5)
                return request(endpoint, "POST", "/api/financial-data", {
                    "importKey": key, "rows": [row(2, 301, revenue)],
                })

            with ThreadPoolExecutor(max_workers=2) as pool:
                tasks = [pool.submit(send, "race-a", "100.00"), pool.submit(send, "race-b", "101.00")]
                responses = [task.result(timeout=17) for task in tasks]
            self.assertEqual([status for status, _ in responses], [201, 201])
            self.assertEqual(sorted(receipt["rows"][0]["status"] for _, receipt in responses), ["conflict", "inserted"])
            status, stored = request(endpoint, "GET", "/api/financial-data?tenantId=301")
            self.assertEqual((status, len(stored)), (200, 1))
            winning_index = next(i for i, (_, receipt) in enumerate(responses)
                                 if receipt["rows"][0]["status"] == "inserted")
            self.assertEqual(stored[0]["revenueCents"], (10000, 10100)[winning_index])

    def test_database_write_error_rolls_back_records_and_receipt(self):
        with server(self.db) as endpoint:
            with sqlite3.connect(self.db) as connection:
                connection.execute("""
                    CREATE TRIGGER test_failure BEFORE INSERT ON monthly_records
                    WHEN NEW.tenant_id = 666 BEGIN SELECT RAISE(ABORT, 'test failure'); END
                """)
            payload = {"importKey": "transaction-fault", "rows": [row(2, 601), row(3, 666)]}
            self.assertEqual(request(endpoint, "POST", "/api/financial-data", payload)[0], 500)
            self.assertEqual(request(endpoint, "GET", "/api/imports/transaction-fault")[0], 404)
            self.assertEqual(request(endpoint, "GET", "/api/financial-data?tenantId=601"), (200, []))


if __name__ == "__main__":
    unittest.main(verbosity=2)

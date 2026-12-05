"""Exercise the MCP protocol and repository read boundary using synthetic files."""
import asyncio
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('interview_server', ROOT / 'interview-mcp/server.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

class AccessTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        subprocess.run(['git', 'init', '-q', str(self.root)], check=True)
        (self.root / 'safe.md').write_text('first\nsecond\n')
        (self.root / '.env').write_text('synthetic-secret')
        (self.root / 'outside.md').symlink_to('/etc/hosts')
        subprocess.run(['git', '-C', str(self.root), 'add', '-f', 'safe.md', '.env', 'outside.md'], check=True)
        subprocess.run(['git', '-C', str(self.root), '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'fixture'], check=True)
        self.old = module.ROOT; module.ROOT = self.root
    def tearDown(self):
        module.ROOT = self.old; self.temp.cleanup()
    def test_access_boundary(self):
        self.assertEqual(module.read_tracked('safe.md'), 'first\nsecond\n')
        for path in ['.env', '../safe.md', '/etc/hosts', 'missing.md', '.git/config']:
            with self.subTest(path=path), self.assertRaises(ValueError): module.read_tracked(path)
        with self.assertRaises(OSError): module.read_tracked('outside.md')
    def test_read_bounds_and_search(self):
        value = module.read_repository_file('safe.md', 2, 2)
        self.assertEqual(value['content'], '2: second')
        with self.assertRaises(ValueError): module.read_repository_file('safe.md', 1, 251)
        hits = module.search_repository('second')['matches']
        self.assertEqual([(h['path'], h['line']) for h in hits], [('safe.md', 2)])

class ProtocolTest(unittest.TestCase):
    def test_stdio_connection(self):
        from mcp import ClientSession
        from mcp.client.stdio import stdio_client, StdioServerParameters
        async def exercise():
            params = StdioServerParameters(command=os.fspath(Path(os.sys.executable)), args=[os.fspath(ROOT / 'interview-mcp/server.py')], cwd=ROOT)
            async with stdio_client(params) as (read, write):
                async with ClientSession(read, write) as session:
                    await session.initialize()
                    result = await session.list_tools()
                    names = {x.name for x in result.tools}
                    self.assertTrue({'list_repository_files', 'read_repository_file', 'search_repository', 'interview_questions', 'knowledge_graph_status'} <= names)
                    response = await session.call_tool('read_repository_file', {'path': 'README.md', 'start_line': 1, 'end_line': 3})
                    self.assertFalse(response.isError)
                    self.assertIn('HomeSentinel', str(response.content))
                    denied = await session.call_tool('read_repository_file', {'path': '.env'})
                    self.assertTrue(denied.isError)
        asyncio.run(exercise())

if __name__ == '__main__': unittest.main()

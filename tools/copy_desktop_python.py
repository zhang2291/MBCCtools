"""Stage the standard Windows Python runtime and the Agent's installed dependencies."""
from importlib import metadata
from pathlib import Path
import shutil
import sys


def main():
    target = Path(sys.argv[1])
    source = Path(sys.base_prefix).resolve()
    target.mkdir(parents=True, exist_ok=True)
    for file in source.iterdir():
        if file.is_file() and (file.suffix.lower() == ".dll" or file.name in {"python.exe", "LICENSE.txt"}):
            shutil.copy2(file, target / file.name)
    excluded = shutil.ignore_patterns("__pycache__", "*.pyc", "*.pyo", "site-packages", "test", "tests", "ensurepip")
    for directory in ("DLLs", "Lib"):
        shutil.copytree(source / directory, target / directory, dirs_exist_ok=True, ignore=excluded)

    site = target / "Lib" / "site-packages"
    for name in ("MaaFw", "maaagentbinary", "strenum", "numpy", "Pillow", "openpyxl", "et-xmlfile"):
        distribution = metadata.distribution(name)
        distribution_root = Path(distribution.locate_file("")).resolve()
        if not distribution_root.is_relative_to(source):
            raise ValueError(f"{name} must be installed in the bundled Python environment")
        for member in distribution.files or []:
            original = Path(distribution.locate_file(member)).resolve()
            if not original.is_relative_to(distribution_root) or not original.is_file():
                continue
            relative = original.relative_to(distribution_root)
            if "__pycache__" in relative.parts or relative.suffix in (".pyc", ".pyo"):
                continue
            destination = site / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(original, destination)


if __name__ == "__main__":
    main()

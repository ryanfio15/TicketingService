"""Deletes a slice, with its servers and everything on them. Usage: delete.py <slice name>

Asks you to type the name again. This cannot be undone.
"""
import sys

from common import manager, show

if len(sys.argv) != 2:
    sys.exit(__doc__)
slice_ = manager().get_slice(name=sys.argv[1])
show(slice_)
if input("Type the slice name to delete it: ") != slice_.get_name():
    sys.exit("Not deleted.")
slice_.delete()
print("deleted")

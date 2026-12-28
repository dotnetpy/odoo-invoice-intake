# Shared by the hooks: writes the blocked terms, one per line, to the file named in $1.
# The lists live outside the repository, so the terms are never committed or printed.
# INVOICE_INTAKE_BLOCKED_TERMS overrides the default lists, as a colon-separated list of files.
blocked_terms() {
    lists="${INVOICE_INTAKE_BLOCKED_TERMS:-$HOME/.config/odoo-invoice-intake/private-terms:$HOME/.config/odoo-invoice-intake/authorship-terms}"
    : > "$1"
    old_ifs=$IFS
    IFS=:
    for list in $lists; do
        if [ -f "$list" ]; then
            grep -v -e '^[[:space:]]*#' -e '^[[:space:]]*$' "$list" >> "$1" || true
        else
            echo "warning: $list not found; its terms are not checked" >&2
        fi
    done
    IFS=$old_ifs
}

/** A customer has a person and often a business, and is asked for by either: 'Lim Trading, Ana Lim'. */
export function customerNames(customer) {
  const person = [customer?.FirstName, customer?.LastName].map((part) => String(part ?? '').trim()).filter((part) => /[\p{L}\p{N}]/u.test(part)).join(' ');
  const company = String(customer?.Company ?? '').trim();
  return [...new Set([company, person])].filter(Boolean).join(', ');
}

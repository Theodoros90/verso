import { describe, expect, it } from 'vitest'

import { pastedPicture } from './SharedImagesPanel'

const PNG_B64 = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=='
// The first bytes of a JPEG (FF D8 FF E0 …), enough for the type check.
const JPEG_B64 = '/9j/4AAQSkZJRgABAQ=='

describe('pastedPicture (base64 pasted into the Shared images tab)', () => {
  it('turns bare base64 into a data URI, with its type read from the bytes', () => {
    expect(pastedPicture(PNG_B64)).toBe(`data:image/png;base64,${PNG_B64}`)
    expect(pastedPicture(JPEG_B64)).toBe(`data:image/jpeg;base64,${JPEG_B64}`)
  })

  it('accepts a whole data URI, and ignores spaces and line breaks', () => {
    expect(pastedPicture(`  data:image/png;base64,${PNG_B64.slice(0, 20)}\r\n${PNG_B64.slice(20)}  `)).toBe(`data:image/png;base64,${PNG_B64}`)
  })

  it.each([
    ['', 'Paste the base64'],
    ['not base64!', "isn't valid base64"],
    ['R0lGODlhAQABAAAAACw=', 'not a PNG or JPEG'],
    [`data:image/gif;base64,${PNG_B64}`, 'Only PNG or JPEG'],
    [`data:image/jpeg;base64,${PNG_B64}`, 'not a PNG or JPEG'], // says JPEG, is a PNG
    ['data:image/png,abc', 'data:image/png;base64'],
    ['https://example.com/logo.png', "isn't valid base64"],
  ])('refuses %j', (text, message) => {
    expect(() => pastedPicture(text)).toThrow(message)
  })

  it('refuses a picture over the size limit', () => {
    expect(() => pastedPicture(PNG_B64.slice(0, 12) + 'A'.repeat(700_000))).toThrow('larger than 500 KB')
  })
})

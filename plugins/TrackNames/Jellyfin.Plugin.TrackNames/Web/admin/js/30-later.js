// The tab this version doesn't have yet: Review, the AI research's proposals (1.1). It says what it will hold and
// loads nothing.
const TR_LATER = {
    Review: 'The names the AI research proposes, with their sources, to approve, edit or reject.'
};

function trLaterTab(name) {
    const element = trEl('div', { class: trClass('section') }, [
        trEl('h3', { class: trClass('heading'), text: name }),
        trEl('p', { id: 'TrackNames' + name + 'Text', text: TR_LATER[name] }),
        trEl('p', { id: 'TrackNames' + name + 'Later', class: trClass('hint'), text: 'Coming with the AI research, in a later version.' })
    ]);
    return {
        element: element,
        update: function () {}
    };
}
